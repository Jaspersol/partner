using System.Text.Json;
using Partner.Api.Settings;
using Partner.Api.Voice;
using Partner.Core.Agent.Files;
using Partner.Core.Agent.Tools;

namespace Partner.Api.Skills;

internal sealed class PartnerConfigTool(ApiContext context, EnginePackage enginePackage) : ITool
{
    public const string ToolName = "partner_config";
    public const string AppListName = "partner_app_list";
    public const string AppReadName = "partner_app_read";
    private static readonly string[] Sections =
    ["paths", "model", "input", "output", "asr", "tts", "local", "desktop", "files", "mcp", "skills", "memory", "web", "agents", "services", "pet"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ToolSpec Spec { get; } = new(
        ToolName,
        "读取 Partner 的实际数据路径或当前运行设置中的一组参数。密钥和令牌仅显示是否已设置。",
        JsonSerializer.Serialize(new
        {
            type = "object",
            properties = new { section = new { type = "string", @enum = Sections } },
            required = new[] { "section" },
            additionalProperties = false,
        }));

    public Task<ToolResult> InvokeAsync(string argumentsJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            using var arguments = JsonDocument.Parse(argumentsJson);
            if (arguments.RootElement.ValueKind == JsonValueKind.Object
                && arguments.RootElement.TryGetProperty("section", out var section)
                && section.ValueKind == JsonValueKind.String)
            {
                return Task.FromResult(ReadSection(section.GetString()!));
            }
        }
        catch (JsonException)
        {
        }
        return Task.FromResult(new ToolResult(false, "请选择要读取的配置组 section。"));
    }

    private ToolResult ReadSection(string section)
    {
        if (section == "paths")
        {
            return JsonResult(new
            {
                appDirectory = enginePackage.AppDir,
                workspace = context.Workspace,
                configDirectory = Path.GetDirectoryName(context.Settings.Path),
                configFile = context.Settings.Path,
                configFileExists = File.Exists(context.Settings.Path),
                enginesDirectory = enginePackage.Root,
                petDirectory = context.Pet.Root,
            });
        }

        var (settings, revision) = context.Settings.Snapshot();
        if (section == "services")
        {
            return JsonResult(settings.Services.Instances.Select(ServiceSettingsView.From));
        }

        if (section == "model")
        {
            return JsonResult(new
            {
                saved = SettingsView.From(settings, revision).Model,
                environmentKeysSet = new
                {
                    baseUrl = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PARTNER_LLM_BASE_URL")),
                    model = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PARTNER_LLM_MODEL")),
                    protocol = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PARTNER_LLM_PROTOCOL")),
                    apiKey = context.Settings.ModelApiKeySetEnvironmentVariable,
                },
            });
        }

        object? value = section switch
        {
            "input" => settings.Input,
            "output" => settings.Output,
            "asr" => settings.Asr,
            "tts" => settings.Tts,
            "local" => settings.Local,
            "desktop" => settings.Desktop,
            "files" => settings.Files,
            "mcp" => settings.Mcp,
            "skills" => settings.Skills,
            "memory" => settings.Memory,
            "web" => settings.Web with { Proxy = settings.Web.Proxy is null ? null : "已设置" },
            "agents" => SettingsView.From(settings, revision).Agents,
            "pet" => settings.Pet,
            _ => null,
        };
        return value is null ? new ToolResult(false, "未知的 Partner 配置组。") : JsonResult(value);
    }

    private static ToolResult JsonResult<T>(T value) => new(true, JsonSerializer.Serialize(value, Json));

    public static void Register(InMemoryToolRegistry tools, ApiContext context, EnginePackage enginePackage)
    {
        tools.Register(new PartnerConfigTool(context, enginePackage));

        var policy = new FileAccessPolicy([enginePackage.AppDir], [context.Workspace, context.Pet.Root]);
        tools.Register(new AppFileTool(new FileListTool(policy), AppListName,
            "列出 Partner 安装目录内的文件。相对路径从安装目录开始。运行设置用 partner_config 查询。"));
        tools.Register(new AppFileTool(new FileReadTool(policy), AppReadName,
            "读取 Partner 安装目录内的文本文件。相对路径从安装目录开始。运行设置用 partner_config 查询。"));
    }

    private sealed class AppFileTool(ITool tool, string name, string description) : ITool
    {
        public ToolSpec Spec { get; } = tool.Spec with { Name = name, Description = description };

        public Task<ToolResult> InvokeAsync(string argumentsJson, CancellationToken ct = default) =>
            tool.InvokeAsync(argumentsJson, ct);
    }
}

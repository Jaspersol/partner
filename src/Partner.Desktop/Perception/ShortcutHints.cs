namespace Partner.Desktop.Perception;

public sealed record ShortcutHints(string? AcceleratorKey, string? AccessKey, string? AriaKeyShortcuts)
{
    internal static ShortcutHints? Create(string? accelerator = null, string? access = null, string? aria = null)
    {
        accelerator = Bounded(accelerator);
        access = Bounded(access);
        aria = Bounded(aria);
        return accelerator is null && access is null && aria is null ? null : new(accelerator, access, aria);
    }

    private static string? Bounded(string? value) =>
        value is { Length: > 0 and <= 120 } && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}

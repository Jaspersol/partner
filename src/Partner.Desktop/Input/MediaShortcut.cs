using Partner.Desktop.Tools;

namespace Partner.Desktop.Input;

internal sealed record MediaShortcut(ushort Key, IReadOnlyList<ushort> Modifiers)
{
    public static MediaShortcut? ParseAria(string? value)
    {
        var aliases = value?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (aliases is not { Length: 1 }) return null;
        var parts = aliases[0].Split('+');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("Control", StringComparison.OrdinalIgnoreCase)) parts[i] = "Ctrl";
        }
        return Parse(string.Join('+', parts));
    }

    public static MediaShortcut? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split('+', StringSplitOptions.TrimEntries);
        var modifiers = new List<ushort>(3);
        foreach (var part in parts.AsSpan(0, parts.Length - 1))
        {
            if (!InputInjector.ModifierKeys.TryGetValue(part, out var modifier) || modifiers.Contains(modifier)) return null;
            modifiers.Add(modifier);
        }

        var keyName = parts[^1].ToUpperInvariant();
        var key = keyName switch
        {
            "SPACE" or "SPACEBAR" => 0x20,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1b,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "DELETE" => 0x2e,
            [>= 'A' and <= 'Z'] or [>= '0' and <= '9'] => keyName[0],
            _ when keyName.StartsWith('F') && int.TryParse(keyName.AsSpan(1), out var number) && number is >= 1 and <= 24 => 0x6f + number,
            _ => 0,
        };
        // Unmodified keys may activate whatever has focus. Space is checked against the player root at delivery.
        return key == 0 || SystemShortcutGuard.IsBlocked((ushort)key, modifiers)
            || (modifiers.Count == 0 && key != 0x20)
            ? null : new MediaShortcut((ushort)key, modifiers);
    }
}

namespace Partner.Desktop.Input;

public enum MediaKeyboardDeviceKind
{
    VirtualHid,
    ExternalHardware,
}

/// <summary>An explicitly configured keyboard adapter using its device's documented interface.</summary>
/// <remarks>
/// Partner uses these devices only for a resolved application chord on the current foreground window.
/// The adapter must support one complete chord, including key releases, and report uncertain or partial
/// delivery as <see cref="DeliveryEvidence.Unknown"/>. Discovery by hardware ID alone cannot provide this contract.
/// </remarks>
public interface IMediaKeyboardDevice
{
    MediaKeyboardDeviceKind Kind { get; }

    bool CanSend(ushort key, IReadOnlyList<ushort> modifiers);

    Task<InjectionResult> SendAsync(ushort key, IReadOnlyList<ushort> modifiers, CancellationToken ct);
}

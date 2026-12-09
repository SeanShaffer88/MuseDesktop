namespace MuseDesktop.Core;

/// <summary>
/// The text prompt's length rules. The prompt window clamps its
/// limit into range at construction. A text fits when its length
/// does not pass the limit. The window's OK handler and the smoke
/// test call the same rule, so the check and the product path
/// cannot drift apart.
/// </summary>
public static class PromptTextRules
{
    /// <summary>The smallest limit a prompt accepts.</summary>
    public const int MinLimit = 1;

    /// <summary>The largest limit a prompt accepts.</summary>
    public const int MaxLimit = 1_000_000;

    /// <summary>Clamps a requested limit into the supported range.</summary>
    public static int ClampLimit(int limit) => Math.Clamp(limit, MinLimit, MaxLimit);

    /// <summary>True when a text of this length fits the limit.</summary>
    public static bool IsWithinLimit(int length, int limit) => length <= limit;
}

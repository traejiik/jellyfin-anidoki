using System;
using System.Linq;
using jellyfin_anidoki.Settings;

namespace jellyfin_anidoki.Playback;

/// <summary>How much skipping a watch may hold and still count (D2).</summary>
public enum SeekProtection {
    /// <summary>Only the position counts, however the player got there.</summary>
    Off,
    /// <summary>40% of the runtime may be skipped.</summary>
    Relaxed,
    /// <summary>20% of the runtime may be skipped. The default (D4).</summary>
    Balanced,
    /// <summary>10% of the runtime may be skipped.</summary>
    Strict,
    /// <summary>The user's own share of the runtime may be skipped.</summary>
    Custom
}

/// <summary>
/// How skipped time is treated in one watch. All skips outside recognised segments share <see cref="AllowancePercent"/> of the
/// runtime. Openings, endings and the like cost none of it while <see cref="RecogniseSegments"/> is on.
/// </summary>
public sealed record SeekPolicy {
    /// <summary>The most a custom allowance can be, as a share of the runtime.</summary>
    public const int MaxCustomPercent = 50;

    /// <summary>The custom allowance before anyone sets one, the same as <see cref="SeekProtection.Balanced"/>.</summary>
    public const int DefaultCustomPercent = 20;

    /// <summary>What applies when nobody has chosen, on new and upgraded servers alike (D4, D4a).</summary>
    public static readonly SeekPolicy Default = For(SeekProtection.Balanced);

    private SeekPolicy(SeekProtection protection, int allowancePercent, bool recogniseSegments) {
        Protection = protection;
        AllowancePercent = allowancePercent;
        RecogniseSegments = recogniseSegments;
    }

    public SeekProtection Protection { get; }

    /// <summary>How much of the runtime may be skipped; 0 when <see cref="Protection"/> is off, which measures no skips.</summary>
    public int AllowancePercent { get; }

    /// <summary>Whether skipped segments are credited. Never when <see cref="Protection"/> is off, which has no use for them.</summary>
    public bool RecogniseSegments { get; }

    /// <summary>The policy for a choice. One that is not valid, such as a custom share over the limit, gives the default protection.</summary>
    /// <param name="customPercent">The share of the runtime for <see cref="SeekProtection.Custom"/>; ignored otherwise.</param>
    public static SeekPolicy For(SeekProtection protection, int? customPercent = null, bool recogniseSegments = true) => protection switch {
        SeekProtection.Off => new SeekPolicy(protection, 0, false),
        SeekProtection.Relaxed => new SeekPolicy(protection, 40, recogniseSegments),
        SeekProtection.Strict => new SeekPolicy(protection, 10, recogniseSegments),
        SeekProtection.Custom when customPercent is int percent && IsValidCustom(percent) => new SeekPolicy(protection, percent, recogniseSegments),
        _ => new SeekPolicy(SeekProtection.Balanced, 20, recogniseSegments)
    };

    /// <summary>
    /// The policy for a user's next watch. Each of the three settings is the user's own, or the admin's default while they have none.
    /// A stored value that is not valid counts as none.
    /// </summary>
    public static SeekPolicy ForUser(PluginConfiguration? configuration, Guid userId) =>
        Resolve(configuration?.UserConfig?.FirstOrDefault(config => config.UserId == userId), configuration);

    /// <inheritdoc cref="ForUser"/>
    public static SeekPolicy Resolve(UserEditableConfig? user, PluginConfiguration? defaults) => For(
        Valid(user?.SeekProtection) ?? Valid(defaults?.DefaultSeekProtection) ?? SeekProtection.Balanced,
        Valid(user?.CustomSkipPercent) ?? Valid(defaults?.DefaultCustomSkipPercent) ?? DefaultCustomPercent,
        user?.RecogniseSegments ?? defaults?.DefaultRecogniseSegments ?? true);

    /// <summary>Why a choice cannot be saved, or null when it can. A value that is already stored may stay, so it never blocks other settings.</summary>
    public static string? Problem(SeekProtection? protection, int? customPercent, SeekProtection? storedProtection, int? storedPercent) {
        if (protection != storedProtection && protection != null && Valid(protection) == null)
            return "Choose a seek protection from Off, Relaxed, Balanced, Strict and Custom.";
        if (customPercent != storedPercent && customPercent != null && Valid(customPercent) == null)
            return $"Choose a custom skip allowance from 0% to {MaxCustomPercent}%.";
        return null;
    }

    private static SeekProtection? Valid(SeekProtection? protection) => protection is { } chosen && Enum.IsDefined(chosen) ? chosen : null;

    private static int? Valid(int? percent) => percent is int chosen && IsValidCustom(chosen) ? chosen : null;

    public static bool IsValidCustom(int percent) => percent is >= 0 and <= MaxCustomPercent;

    /// <summary>How much of an item may be skipped, outside its recognised segments.</summary>
    public long Allowance(long runtimeTicks) => runtimeTicks * AllowancePercent / 100;
}

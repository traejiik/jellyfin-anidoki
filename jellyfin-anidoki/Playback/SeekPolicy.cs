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
    Strict
}

/// <summary>
/// How skipped time is treated in one watch. All skips outside recognised segments share <see cref="AllowancePercent"/> of the
/// runtime. Openings, endings and the like cost none of it while <see cref="RecogniseSegments"/> is on.
/// </summary>
public sealed record SeekPolicy {
    /// <summary>What applies when nobody has chosen, on new and upgraded servers alike (D4, D4a).</summary>
    public static readonly SeekPolicy Default = For(SeekProtection.Balanced);

    private SeekPolicy(SeekProtection protection, int allowancePercent, bool recogniseSegments) {
        Protection = protection;
        AllowancePercent = allowancePercent;
        RecogniseSegments = recogniseSegments;
    }

    public SeekProtection Protection { get; }

    /// <summary>How much of the runtime may be skipped; 0 when <see cref="Protection"/> is off, which measures no skips.</summary>
    public int AllowancePercent { get; internal init; }

    /// <summary>Whether skipped segments are credited. Never when <see cref="Protection"/> is off, which has no use for them.</summary>
    public bool RecogniseSegments { get; }

    /// <summary>The policy for a choice. One that is not valid gives the default protection.</summary>
    public static SeekPolicy For(SeekProtection protection, bool recogniseSegments = true) => protection switch {
        SeekProtection.Off => new SeekPolicy(protection, 0, false),
        SeekProtection.Relaxed => new SeekPolicy(protection, 40, recogniseSegments),
        SeekProtection.Strict => new SeekPolicy(protection, 10, recogniseSegments),
        _ => new SeekPolicy(SeekProtection.Balanced, 20, recogniseSegments)
    };

    /// <summary>
    /// The policy for a user's next watch. Each of the two settings is the user's own, or the admin's default while they have none.
    /// A stored value that is not valid counts as none.
    /// </summary>
    public static SeekPolicy ForUser(PluginConfiguration? configuration, Guid userId) =>
        Resolve(configuration?.UserConfig?.FirstOrDefault(config => config.UserId == userId), configuration);

    /// <inheritdoc cref="ForUser"/>
    public static SeekPolicy Resolve(UserEditableConfig? user, PluginConfiguration? defaults) => For(
        Valid(user?.SeekProtection) ?? Valid(defaults?.DefaultSeekProtection) ?? SeekProtection.Balanced,
        user?.RecogniseSegments ?? defaults?.DefaultRecogniseSegments ?? true);

    /// <summary>Why a choice cannot be saved, or null when it can. A value that is already stored may stay, so it never blocks other settings.</summary>
    public static string? Problem(SeekProtection? protection, SeekProtection? stored) =>
        protection != stored && protection != null && Valid(protection) == null ? "Choose a seek protection from Off, Relaxed, Balanced and Strict." : null;

    private static SeekProtection? Valid(SeekProtection? protection) => protection is { } chosen && Enum.IsDefined(chosen) ? chosen : null;

    /// <summary>How much of an item may be skipped, outside its recognised segments.</summary>
    public long Allowance(long runtimeTicks) => runtimeTicks * AllowancePercent / 100;
}

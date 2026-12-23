using System;
using System.Collections.Concurrent;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Picks which playback progress reports get a Debug line. Clients report every second or so, which buried everything
/// else in the AniDōki log, so a user's playback gets a line when it first reports, when the decision about it changes, on a
/// pause or resume, on a seek, and once a minute in between. A pause writes nothing more, however long it lasts.
/// </summary>
internal sealed class ProgressLogGate {
    internal const long EverySeconds = 60;

    /// <summary>A jump of more than this between two reports is a seek, not playback.</summary>
    internal const long SeekSeconds = 30;

    /// <summary>A stop that never arrived leaves its session behind; past this many, the gate starts over.</summary>
    private const int MaxSessions = 1000;

    private readonly ConcurrentDictionary<string, Seen> _sessions = new();

    public bool ShouldLog(string session, PlaybackDecision decision) {
        long seconds = (decision.PositionTicks ?? 0) / TimeSpan.TicksPerSecond;
        bool paused = decision.IsPaused;
        if (!_sessions.TryGetValue(session, out Seen previous)) {
            if (_sessions.Count >= MaxSessions)
                _sessions.Clear();
            _sessions[session] = new Seen(seconds, seconds, paused, decision.Reason);
            return true;
        }
        // Some clients leave the position out now and then; that is not a seek to 0 or a new decision.
        if (decision.Reason == DecisionReason.NoPosition)
            return false;
        bool log = paused != previous.Paused
            || Changed(previous.Reason, decision.Reason)
            || Math.Abs(seconds - previous.Last) > SeekSeconds
            || Math.Abs(seconds - previous.Logged) >= EverySeconds;
        _sessions[session] = new Seen(log ? seconds : previous.Logged, seconds, paused, decision.Reason);
        return log;
    }

    /// <summary>What always follows by itself is not a change: the report after the first, and the one after the percentage was passed.</summary>
    private static bool Changed(DecisionReason previous, DecisionReason current) =>
        previous != current && previous != DecisionReason.Began && (previous, current) != (DecisionReason.ReachedTarget, DecisionReason.AlreadyCounted);

    public void Forget(string session) => _sessions.TryRemove(session, out _);

    /// <param name="Logged">The position of the last report that got a line.</param>
    /// <param name="Last">The position of the last report.</param>
    /// <param name="Reason">What the last report meant.</param>
    private readonly record struct Seen(long Logged, long Last, bool Paused, DecisionReason Reason);
}

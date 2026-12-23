using System;
using System.IO;
using System.Threading.Tasks;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using Microsoft.Extensions.Logging.Abstractions;

namespace jellyfin_anidoki_unit_tests.Operations;

internal sealed class MutableTime(DateTimeOffset now) : TimeProvider {
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class OperationTestSupport {
    public static (OperationStore Store, OperationRunner Runner) Create(string directory, TimeProvider? clock = null) {
        var store = new OperationStore(new AniDokiDatabase(Path.Combine(directory, "anidoki.db")), clock ?? TimeProvider.System);
        return (store, new OperationRunner(store, NullLogger<OperationRunner>.Instance));
    }

    /// <summary>The completion ledger on the same database file as <see cref="Create"/>.</summary>
    public static CompletionLedger Ledger(string directory, TimeProvider? clock = null) =>
        new(new AniDokiDatabase(Path.Combine(directory, "anidoki.db")), clock ?? TimeProvider.System);

    /// <summary>Makes every new row in <paramref name="table"/> fail, as a busy or full database does, without the wait.</summary>
    public static void Refuse(string directory, string table) => Run(directory, $"CREATE TRIGGER refuse_{table} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT, 'fixture refusal'); END");

    public static void Accept(string directory, string table) => Run(directory, $"DROP TRIGGER refuse_{table}");

    public static void Run(string directory, string sql) {
        using var connection = new AniDokiDatabase(Path.Combine(directory, "anidoki.db")).Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static ProviderWriteOutcome Outcome(OutcomeKind kind, bool meaningful = false) =>
        new(ApiName.AniList, "500", "Fixture Show", kind, null, null, false, "progress", meaningful);

    public static string NewDirectory() {
        string directory = Path.Combine(Path.GetTempPath(), "anidoki-operations-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static async Task WaitUntil(Func<bool> condition) {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was not met within 10 seconds.");
            await Task.Delay(20);
        }
    }
}

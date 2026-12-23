using System;
using System.IO;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests;

/// <summary>Database files for tests that need one but do not look at it. They are deleted when the run ends.</summary>
[SetUpFixture]
public class TestDatabases {
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "anidoki-tests-" + Guid.NewGuid());

    public static string NewFile() => Path.Combine(Folder, Guid.NewGuid().ToString("N"), "anidoki.db");

    [OneTimeTearDown]
    public void Delete() {
        if (Directory.Exists(Folder))
            Directory.Delete(Folder, true);
    }
}

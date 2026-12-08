using System.IO.Compression;
using System.Text.Json;
using NorthStar.Core;

internal static class MigrationPreferencesTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Migration preference regression assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static GameInstance Instance() => new() { Id = "fixture", Name = "Fixture", VersionId = "1.21.4" };
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("global launch preferences inherit until explicit instance override and round trip with isolation", async () =>
        {
            var config = Path.Combine(root, "global-preferences");
            using var workspace = new LauncherWorkspace(config, new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "global-preferences-game");
            workspace.Settings.DefaultIsolation = "shared";
            workspace.Settings.Launch = new LaunchOptions { JvmArguments = ["-Dglobal=value with spaces"], GameArguments = ["--fixture"], Fullscreen = true, CustomResolution = true, Width = 1440, Height = 900 };
            workspace.Save();
            using var loaded = new LauncherWorkspace(config, new DenyVault());
            var instance = Instance();
            Check(loaded.Settings.DefaultIsolation == "shared" && LaunchOptions.Effective(loaded.Settings, instance).JvmArguments.Single() == "-Dglobal=value with spaces");
            instance.Launch = new LaunchOptions(); Check(!LaunchOptions.Effective(loaded.Settings, instance).Fullscreen);
            instance.Launch = null; Check(LaunchOptions.Effective(loaded.Settings, instance).Width == 1440);
            loaded.Settings.Launch.GameArguments = ["--accessToken=private"];
            await Reject<ArgumentException>(() => Task.FromResult(LaunchOptions.Effective(loaded.Settings, instance)));
            loaded.Settings.DefaultIsolation = "version";
            await Reject<ArgumentException>(() => loaded.InstallAsync(new("fixture", "release", "https://fixture.invalid/no-network", "", ""), "Fixture", "原版", null));
            var pack = Instance(); pack.Id = "pack-test"; pack.Isolation = "shared";
            await Reject<ArgumentException>(() => { loaded.Instances.Save(pack); return Task.CompletedTask; });
            Check(!Directory.Exists(Path.Combine(loaded.Settings.GameDirectory, "versions")));
        });
        test("automatic backups contain only saves and restore without changing mods config or game version", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "saves-only")); var instance = Instance(); store.Save(instance);
            var game = store.GameDirectory(instance);
            Directory.CreateDirectory(Path.Combine(game, "saves", "world")); Directory.CreateDirectory(Path.Combine(game, "mods"));
            var world = Path.Combine(game, "saves", "world", "level.dat"); var mod = Path.Combine(game, "mods", "fixture.jar");
            File.WriteAllText(world, "world-before"); File.WriteAllText(mod, "mod-before"); File.WriteAllText(Path.Combine(game, "options.txt"), "settings-before");
            var automatic = await store.CreateAutomaticBackupAsync(instance, new()); Check(automatic is not null);
            using (var zip = ZipFile.OpenRead(automatic!)) Check(zip.Entries.Any(e => e.FullName == "saves/world/level.dat") && zip.Entries.All(e => e.FullName.StartsWith("saves/") || e.FullName.StartsWith("_northstar/")));
            File.WriteAllText(world, "world-after"); File.WriteAllText(mod, "mod-after"); File.WriteAllText(Path.Combine(game, "options.txt"), "settings-after");
            instance.VersionId = "1.21.5"; store.Save(instance);
            await store.RestoreAsync(instance, automatic!);
            Check(File.ReadAllText(world) == "world-before" && File.ReadAllText(mod) == "mod-after" && File.ReadAllText(Path.Combine(game, "options.txt")) == "settings-after" && instance.VersionId == "1.21.5");
            Check(store.Snapshots(instance).Any(s => s.Recovery && !s.Automatic));
            var empty = new GameInstance { Id = "empty", Name = "Empty", VersionId = "1.21.4" }; store.Save(empty);
            Directory.CreateDirectory(Path.Combine(store.GameDirectory(empty), "saves"));
            Check(await store.CreateAutomaticBackupAsync(empty, new()) is null);
        });
        test("backup retention protects newest pinned manual and recovery snapshots and keeps limits per source", async () =>
        {
            var shared = Path.Combine(root, "shared-backups");
            var store = new InstanceStore(Path.Combine(root, "retention-a"), shared); var instance = Instance(); store.Save(instance);
            var saves = Path.Combine(store.GameDirectory(instance), "saves"); Directory.CreateDirectory(saves); File.WriteAllText(Path.Combine(saves, "level.dat"), "world");
            var first = await store.CreateAutomaticBackupAsync(instance, new()); store.SetBackupPinned(instance, first!, true);
            var middle = await store.CreateAutomaticBackupAsync(instance, new());
            var manual = await store.BackupAsync(instance); var recovery = await store.BackupAsync(instance, recovery: true);
            var newest = await store.CreateAutomaticBackupAsync(instance, new() { KeepCount = 1 });
            Check(File.Exists(first) && !File.Exists(middle) && File.Exists(manual) && File.Exists(recovery) && File.Exists(newest));
            store.SetBackupPinned(instance, first!, false);
            Check(store.PruneAutomaticBackups(instance, new() { KeepCount = 1 }) == 1 && !File.Exists(first));
            var oversized = await store.CreateAutomaticBackupAsync(instance, new());
            using (var inflated = ZipFile.Open(oversized!, ZipArchiveMode.Update))
            {
                var entry = inflated.CreateEntry("saves/large.dat", CompressionLevel.NoCompression);
                using var output = entry.Open(); var block = new byte[1024 * 1024]; for (var i = 0; i < 65; i++) output.Write(block);
            }
            Check(store.PruneAutomaticBackups(instance, new() { MaxMiB = 64 }) == 1 && !File.Exists(newest) && File.Exists(oversized));
            Check(store.PruneAutomaticBackups(instance, new() { MaxMiB = 64 }) == 0 && File.Exists(oversized));
            var other = new InstanceStore(Path.Combine(root, "retention-b"), shared); other.Save(Instance());
            Check(other.Backups(Instance()).Count == 0);
            await Reject<ArgumentException>(() => { other.SetBackupPinned(Instance(), oversized!, true); return Task.CompletedTask; });
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Reject<OperationCanceledException>(() => Task.FromResult(store.PruneAutomaticBackups(instance, new(), cancel.Token)));
            await Reject<ArgumentException>(() => Task.FromResult(store.PruneAutomaticBackups(instance, new() { KeepCount = 0 })));
        });
        test("foreign backup metadata and recursive backup destinations fail before changing game content", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "backup-identity-a")); var instance = Instance(); store.Save(instance);
            var game = store.GameDirectory(instance); File.WriteAllText(Path.Combine(game, "options.txt"), "keep");
            var backup = await store.BackupAsync(instance);
            var other = new InstanceStore(Path.Combine(root, "backup-identity-b")); other.Save(Instance());
            var otherGame = other.GameDirectory(Instance()); File.WriteAllText(Path.Combine(otherGame, "options.txt"), "other-keep");
            var otherBackupRoot = Path.Combine(other.Root, "backups", instance.Id); Directory.CreateDirectory(otherBackupRoot);
            var copied = Path.Combine(otherBackupRoot, Path.GetFileName(backup)); File.Copy(backup, copied);
            await Reject<InvalidDataException>(() => other.RestoreAsync(Instance(), copied));
            Check(File.ReadAllText(Path.Combine(otherGame, "options.txt")) == "other-keep");
            var recursive = new InstanceStore(store.Root, Path.Combine(game, "saves", "backups"));
            await Reject<InvalidOperationException>(() => recursive.BackupAsync(instance));
            Check(File.ReadAllText(Path.Combine(game, "options.txt")) == "keep");
        });
        test("Rust isolation global launch and backup preferences import after validation", async () =>
        {
            var source = Path.Combine(root, "legacy-global-preferences");
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { game_directory = Path.Combine(root, "legacy-global-game"), default_isolation = "shared", launch = new { jvm_args = new[] { "-Dlegacy=yes" }, game_args = new[] { "--fixture" }, custom_resolution = true, width = 1600, height = 900, fullscreen = true }, backup_directory = Path.Combine(root, "legacy-backups"), backup_policy = new { enabled = false, keep_count = 7, max_mib = 256 } });
            using var workspace = new LauncherWorkspace(Path.Combine(root, "legacy-global-config"), new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "legacy-global-current"); workspace.Save();
            LegacyImport.Import(workspace, source);
            Check(workspace.Settings.DefaultIsolation == "shared" && workspace.Settings.Launch.Fullscreen && workspace.Settings.Launch.Width == 1600 && workspace.Settings.Launch.JvmArguments.Single() == "-Dlegacy=yes");
            Check(!workspace.Settings.AutomaticBackup && workspace.Settings.BackupPolicy.KeepCount == 7 && workspace.Settings.BackupPolicy.MaxMiB == 256 && workspace.Settings.BackupDirectory.EndsWith("legacy-backups"));
            var before = File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json"));
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { backup_policy = new { keep_count = 0 } });
            await Reject<ArgumentException>(() => { LegacyImport.Import(workspace, source); return Task.CompletedTask; });
            Check(File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json")) == before);
        });
    }
}

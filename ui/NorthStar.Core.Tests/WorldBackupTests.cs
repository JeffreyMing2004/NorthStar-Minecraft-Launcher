using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using NorthStar.Core;

internal static class WorldBackupTests
{
    private static void Check(bool value) { if (!value) throw new Exception("World backup regression assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static GameInstance Instance() => new() { Id = "world-fixture", Name = "World fixture", VersionId = "1.21.4", Launch = new() { Fullscreen = true } };
    private static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("single-world restore preserves other worlds mods and current version and creates a recovery point", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "single-world")); var instance = Instance(); store.Save(instance);
            var game = store.GameDirectory(instance); var first = Path.Combine(game, "saves", "My World", "level.dat"); var second = Path.Combine(game, "saves", "Other", "level.dat");
            Write(first, "first-v1"); Write(second, "second-v1"); Write(Path.Combine(game, "mods", "a.jar"), "mods");
            var backup = await store.BackupWorldAsync(instance, "My World");
            Check(store.Snapshots(instance).Single().World == "My World");
            using (var zip = ZipFile.OpenRead(backup)) Check(zip.Entries.All(e => e.FullName.StartsWith("_northstar/") || e.FullName.StartsWith("saves/My World/")));
            Write(first, "first-v2"); Write(second, "second-v2"); instance.VersionId = "1.21.5"; store.Save(instance);
            await store.RestoreAsync(instance, backup);
            Check(File.ReadAllText(first) == "first-v1" && File.ReadAllText(second) == "second-v2" && File.ReadAllText(Path.Combine(game, "mods", "a.jar")) == "mods" && instance.VersionId == "1.21.5");
            Check(store.Snapshots(instance).Any(s => s.Recovery));
            var recovery = store.Snapshots(instance).Single(s => s.Recovery);
            using var point = ZipFile.OpenRead(recovery.Path); using var reader = new StreamReader(point.GetEntry("saves/My World/level.dat")!.Open()); Check(reader.ReadToEnd() == "first-v2");
            Directory.CreateDirectory(Path.Combine(game, "saves", "Empty"));
            var empty = await store.BackupWorldAsync(instance, "Empty"); Write(Path.Combine(game, "saves", "Empty", "later.dat"), "later");
            await store.RestoreAsync(instance, empty); Check(Directory.Exists(Path.Combine(game, "saves", "Empty")) && !File.Exists(Path.Combine(game, "saves", "Empty", "later.dat")));
        });
        test("single-world backups reject traversal missing directories and cancellation without publishing partial ZIP", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "single-world-rejection")); var instance = Instance(); store.Save(instance);
            foreach (var invalid in new[] { "../world", "a/b", "a\\b", "", "CON", "C:/world" }) await Reject<InvalidDataException>(() => store.BackupWorldAsync(instance, invalid));
            await Reject<DirectoryNotFoundException>(() => store.BackupWorldAsync(instance, "Missing"));
            Write(Path.Combine(store.GameDirectory(instance), "saves", "World", "level.dat"), "world");
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Reject<OperationCanceledException>(() => store.BackupWorldAsync(instance, "World", cancel.Token));
            Check(store.Backups(instance).Count == 0);
        });
        test("single-world archive cannot smuggle other worlds and cancelled restore preserves content", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "single-world-corrupt")); var instance = Instance(); store.Save(instance);
            var world = Path.Combine(store.GameDirectory(instance), "saves", "World", "level.dat"); Write(world, "original");
            var backup = await store.BackupWorldAsync(instance, "World");
            using (var zip = ZipFile.Open(backup, ZipArchiveMode.Update)) { using var writer = new StreamWriter(zip.CreateEntry("saves/Other/level.dat").Open()); writer.Write("foreign"); }
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, backup)); Check(File.ReadAllText(world) == "original");
            var valid = await store.BackupWorldAsync(instance, "World"); using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Reject<OperationCanceledException>(() => store.RestoreAsync(instance, valid, cancel.Token)); Check(File.ReadAllText(world) == "original");
        });
        test("clone options independently exclude saves screenshots servers and preserve launch without stale snapshot metadata", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "clone-options")); var instance = Instance(); store.Save(instance);
            var game = store.GameDirectory(instance);
            foreach (var file in new[] { "saves/World/level.dat", "screenshots/a.png", "servers.dat", "servers.dat_old", "mods/a.jar", "config/a.txt" }) Write(Path.Combine(game, file), file);
            foreach (var options in new[] { new CloneOptions(false, true, false), new CloneOptions(true, false, true), new CloneOptions(false, false, false) })
            {
                var clone = await store.CloneAsync(instance, "Clone", options: options); var target = store.GameDirectory(clone);
                Check(Directory.Exists(Path.Combine(target, "saves")) == options.Saves && Directory.Exists(Path.Combine(target, "screenshots")) == options.Screenshots && File.Exists(Path.Combine(target, "servers.dat")) == options.Servers);
                Check(File.Exists(Path.Combine(target, "mods", "a.jar")) && File.Exists(Path.Combine(target, "config", "a.txt")) && !Directory.Exists(Path.Combine(target, "_northstar")));
                Check(clone.Launch?.Fullscreen == true && clone.Launch != instance.Launch && clone.Isolation == "isolated");
            }
            Check(File.Exists(Path.Combine(game, "saves", "World", "level.dat")) && File.Exists(Path.Combine(game, "servers.dat_old")));
            var count = store.List().Count; using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Reject<OperationCanceledException>(() => store.CloneAsync(instance, "Cancelled", cancel.Token)); Check(store.List().Count == count);
        });
        test("Rust snapshot import verifies hashes preserves flags and single-world scope and leaves source intact", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "rust-snapshot-valid")); var instance = Instance(); store.Save(instance);
            var source = Path.Combine(root, "rust-backups", "snapshot-valid");
            WriteLegacy(source, store, instance, "saves/World/level.dat", "old-world", pinned: true);
            Write(Path.Combine(store.GameDirectory(instance), "saves", "World", "level.dat"), "new-world");
            Write(Path.Combine(store.GameDirectory(instance), "saves", "Other", "level.dat"), "other");
            var imported = await store.ImportLegacySnapshotAsync(instance, source);
            Check(store.Snapshots(instance).Single() is { Pinned: true, World: "World", Scope: "saves" });
            await store.RestoreAsync(instance, imported);
            Check(File.ReadAllText(Path.Combine(store.GameDirectory(instance), "saves", "World", "level.dat")) == "old-world");
            Check(File.ReadAllText(Path.Combine(store.GameDirectory(instance), "saves", "Other", "level.dat")) == "other" && File.Exists(Path.Combine(source, "snapshot.json")) && File.Exists(Path.Combine(source, "data", "saves", "World", "level.dat")));
            await Reject<IOException>(() => store.ImportLegacySnapshotAsync(instance, source));
        });
        test("Rust snapshot import rejects corrupt hashes foreign source traversal and cancelled work without publishing", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "rust-snapshot-invalid")); var instance = Instance(); store.Save(instance);
            foreach (var mode in new[] { "hash", "source", "path", "cancel" })
            {
                var source = Path.Combine(root, "rust-invalid", "snapshot-" + mode);
                WriteLegacy(source, store, instance, mode == "path" ? "saves/World/../../options.txt" : "saves/World/level.dat", "world", invalidHash: mode == "hash", foreignSource: mode == "source");
                if (mode == "cancel") { using var cancel = new CancellationTokenSource(); cancel.Cancel(); await Reject<OperationCanceledException>(() => store.ImportLegacySnapshotAsync(instance, source, cancel.Token)); }
                else await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, source));
                Check(store.Backups(instance).Count == 0 && File.Exists(Path.Combine(source, "snapshot.json")));
            }
        });
        test("Rust full snapshot conversion retains directory entries and recovery flags while rejecting duplicates and internal extra roots", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "rust-snapshot-full")); var instance = Instance(); store.Save(instance);
            var source = Path.Combine(root, "rust-full", "snapshot-full");
            WriteLegacy(source, store, instance, "config/test.txt", "configuration");
            var manifestPath = Path.Combine(source, "snapshot.json");
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
            manifest["scope"] = "Instance"; manifest["world"] = null; manifest["recovery"] = true;
            Directory.CreateDirectory(Path.Combine(source, "data", "mods"));
            manifest["entries"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{"path":"mods","size":0,"hash":null}"""));
            Storage.Write(manifestPath, manifest);
            var imported = await store.ImportLegacySnapshotAsync(instance, source);
            Check(store.Snapshots(instance).Single() is { Scope: "instance", Recovery: true, World: null });
            using (var zip = ZipFile.OpenRead(imported)) Check(zip.GetEntry("config/test.txt") is not null && zip.GetEntry("mods/") is not null);
            var badSource = Path.Combine(root, "rust-full", "snapshot-duplicate"); Directory.Move(source, badSource);
            var badManifest = Path.Combine(badSource, "snapshot.json"); manifest["id"] = "snapshot-duplicate";
            manifest["entries"]!.AsArray().Add(manifest["entries"]![0]!.DeepClone()); Storage.Write(badManifest, manifest);
            await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, badSource));
            manifest["entries"]!.AsArray().RemoveAt(2); manifest["extra_roots"] = new System.Text.Json.Nodes.JsonArray(".nscl"); Storage.Write(badManifest, manifest);
            await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, badSource));
            Check(store.Backups(instance).Count == 1);
        });
    }
    private static void WriteLegacy(string source, InstanceStore store, GameInstance instance, string relative, string value, bool pinned = false, bool invalidHash = false, bool foreignSource = false)
    {
        Directory.CreateDirectory(source); var bytes = Encoding.UTF8.GetBytes(value);
        if (!relative.Contains("..")) Write(Path.Combine(source, "data", relative), value);
        Storage.Write(Path.Combine(source, "snapshot.json"), new { id = Path.GetFileName(source), created = 1700000000, instance, scope = "Saves", bytes = bytes.Length, recovery = false, automatic = false, pinned, world = "World", source = foreignSource ? Path.Combine(store.Root, "other") : store.GameDirectory(instance), entries = new[] { new { path = relative, size = bytes.Length, hash = invalidHash ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(bytes)) } } });
    }
}

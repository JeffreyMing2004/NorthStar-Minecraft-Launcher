using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class ExtraRootBackupTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Extra root backup assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T error) when (typeof(T) != typeof(Exception) || error is IOException or UnauthorizedAccessException) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static void Write(string path, string value) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value); }
    private static (InstanceStore Store, GameInstance Instance) Fixture(string root)
    { var store = new InstanceStore(root); var instance = new GameInstance { Id = "extra-roots", Name = "Extra roots", VersionId = "1.21.4" }; store.Save(instance); return (store, instance); }
    private static JsonObject Legacy(string source, InstanceStore store, GameInstance instance, params string[] roots)
    {
        var entries = new JsonArray(); long total = 0;
        foreach (var (relative, value) in new[] { ("custom/old.txt", "old-custom"), ("custom.dat", "old-file") })
        {
            Write(Path.Combine(source, "data", relative), value); var bytes = Encoding.UTF8.GetBytes(value); total += bytes.Length;
            entries.Add(new JsonObject { ["path"] = relative, ["size"] = bytes.Length, ["hash"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) });
        }
        Directory.CreateDirectory(Path.Combine(source, "data/empty")); entries.Add(new JsonObject { ["path"] = "empty", ["size"] = 0 });
        var manifest = new JsonObject { ["id"] = Path.GetFileName(source), ["source"] = store.GameDirectory(instance), ["instance"] = System.Text.Json.JsonSerializer.SerializeToNode(instance, Storage.Json), ["scope"] = "Instance", ["bytes"] = total, ["extra_roots"] = new JsonArray(roots.Select(root => (JsonNode)JsonValue.Create(root)!).ToArray()), ["entries"] = entries };
        Storage.Write(Path.Combine(source, "snapshot.json"), manifest); return manifest;
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("Rust custom root import restores declared files and empty directories and creates a recovery point with the same extra scope", async () =>
        {
            var (store, instance) = Fixture(Path.Combine(root, "extra-import")); var game = store.GameDirectory(instance);
            var source = Path.Combine(root, "extra-legacy/snapshot-extra"); Legacy(source, store, instance, "custom", "custom.dat", "empty");
            Write(Path.Combine(game, "custom/new.txt"), "new-custom"); Write(Path.Combine(game, "custom.dat"), "new-file"); Write(Path.Combine(game, "unrelated/keep.txt"), "keep");
            var archive = await store.ImportLegacySnapshotAsync(instance, source);
            Check(store.Snapshots(instance).Single().ExtraRoots!.SequenceEqual(new[] { "custom", "custom.dat", "empty" }));
            await store.RestoreAsync(instance, archive);
            Check(File.ReadAllText(Path.Combine(game, "custom/old.txt")) == "old-custom" && !File.Exists(Path.Combine(game, "custom/new.txt")) && File.ReadAllText(Path.Combine(game, "custom.dat")) == "old-file");
            Check(Directory.Exists(Path.Combine(game, "empty")) && File.ReadAllText(Path.Combine(game, "unrelated/keep.txt")) == "keep" && File.Exists(Path.Combine(source, "data/custom/old.txt")));
            var recovery = store.Snapshots(instance).Single(snapshot => snapshot.Recovery); Check(recovery.ExtraRoots!.Count == 3);
            await store.RestoreAsync(instance, recovery.Path);
            Check(File.ReadAllText(Path.Combine(game, "custom/new.txt")) == "new-custom" && File.ReadAllText(Path.Combine(game, "custom.dat")) == "new-file" && !Directory.Exists(Path.Combine(game, "empty")));
        });
        test("normal backups and clones discover CSharp and Rust pack custom roots while preserving clone content switches", async () =>
        {
            foreach (var registry in new[] { "csharp", "rust" })
            {
                var (store, instance) = Fixture(Path.Combine(root, "extra-discovery-" + registry)); var game = store.GameDirectory(instance);
                Write(Path.Combine(game, "custom/config.txt"), "custom"); Directory.CreateDirectory(Path.Combine(game, "custom/empty")); Write(Path.Combine(game, "saves/World/level.dat"), "world"); Write(Path.Combine(game, "logs/private.log"), "private");
                if (registry == "csharp") Storage.Write(Path.Combine(game, ".nscl-pack.json"), new PackReceipt("Fixture", "1", new() { ["custom/config.txt"] = "hash" }));
                else Storage.Write(Path.Combine(game, ".nscl-content.json"), new JsonObject { ["pack"] = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = "custom/config.txt" }) } });
                var backup = await store.BackupAsync(instance); Check(store.Snapshots(instance).Single().ExtraRoots!.Single() == "custom");
                using (var zip = ZipFile.OpenRead(backup)) Check(zip.GetEntry("custom/config.txt") is not null && zip.GetEntry("custom/empty/") is not null && zip.GetEntry("logs/private.log") is null);
                var clone = await store.CloneAsync(instance, "Custom clone", options: new(false, false, false)); var copied = store.GameDirectory(clone);
                Check(File.ReadAllText(Path.Combine(copied, "custom/config.txt")) == "custom" && Directory.Exists(Path.Combine(copied, "custom/empty")) && !Directory.Exists(Path.Combine(copied, "saves")));
            }
        });
        test("custom snapshot scopes reject traversal duplicate reserved internal saves-only and undeclared roots before publication", async () =>
        {
            var (store, instance) = Fixture(Path.Combine(root, "extra-invalid")); var index = 0;
            foreach (var roots in new[] { new[] { "../custom" }, new[] { "custom/nested" }, new[] { "custom", "CUSTOM" }, new[] { "accounts.json" }, new[] { "_northstar" }, new[] { ".nscl" }, new[] { "versions" }, new[] { "CON" }, new[] { "saves" } })
            {
                var source = Path.Combine(root, "extra-reject", "snapshot-" + index++); Legacy(source, store, instance, roots);
                await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, source));
            }
            var saves = Path.Combine(root, "extra-reject/snapshot-saves"); var manifest = Legacy(saves, store, instance, "custom", "custom.dat", "empty"); manifest["scope"] = "Saves"; Storage.Write(Path.Combine(saves, "snapshot.json"), manifest);
            await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, saves));
            var undeclared = Path.Combine(root, "extra-reject/snapshot-undeclared"); Legacy(undeclared, store, instance, "different");
            await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, undeclared)); Check(store.Backups(instance).Count == 0);
        });
        test("forged ZIP extra scope internal directories and file-directory collisions fail before changing game content", async () =>
        {
            var (store, instance) = Fixture(Path.Combine(root, "extra-forged")); var game = store.GameDirectory(instance); Write(Path.Combine(game, "saves/World/level.dat"), "keep");
            var backup = await store.BackupAsync(instance);
            using (var zip = ZipFile.Open(backup, ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("_northstar/backup.json")!; JsonNode record;
                using (var reader = new StreamReader(entry.Open())) record = JsonNode.Parse(reader.ReadToEnd())!;
                entry.Delete(); record["extraRoots"] = new JsonArray("accounts.json"); using var writer = new StreamWriter(zip.CreateEntry("_northstar/backup.json").Open()); writer.Write(record.ToJsonString());
            }
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, backup));
            var next = await store.BackupAsync(instance);
            using (var zip = ZipFile.Open(next, ZipArchiveMode.Update)) zip.CreateEntry("private-empty/");
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, next)); Check(File.ReadAllText(Path.Combine(game, "saves/World/level.dat")) == "keep");
            var wrongType = await store.BackupAsync(instance);
            using (var zip = ZipFile.Open(wrongType, ZipArchiveMode.Update)) zip.CreateEntry("options.txt/");
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, wrongType));
            foreach (var mode in new[] { "directory", "collision" })
            {
                var path = Path.Combine(root, "extra-" + mode + ".zip"); using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) { if (mode == "directory") zip.CreateEntry("../escape/"); else { zip.CreateEntry("same"); zip.CreateEntry("same/child.txt"); } }
                var target = Path.Combine(root, "extra-extract-" + mode); await Reject<InvalidDataException>(() => InstanceStore.ExtractAsync(path, target)); Check(!Directory.Exists(target));
            }
        });
        test("custom root backups reject recursive destinations and pre-cancellation without publishing", async () =>
        {
            var (store, instance) = Fixture(Path.Combine(root, "extra-recursive")); var game = store.GameDirectory(instance); Write(Path.Combine(game, "custom/file.txt"), "keep");
            Storage.Write(Path.Combine(game, ".nscl-pack.json"), new PackReceipt("Fixture", "1", new() { ["custom/file.txt"] = "hash" }));
            var unsafeStore = new InstanceStore(store.Root, Path.Combine(game, "custom/backups")); await Reject<InvalidOperationException>(() => unsafeStore.BackupAsync(instance));
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); await Reject<OperationCanceledException>(() => store.BackupAsync(instance, cancel.Token)); Check(store.Backups(instance).Count == 0);
        });
        test("failed instance metadata publication rolls back restored custom files directories and version", async () =>
        {
            var (store, instance) = Fixture(Path.Combine(root, "extra-rollback")); var game = store.GameDirectory(instance);
            Write(Path.Combine(game, "custom/config.txt"), "old-custom"); Directory.CreateDirectory(Path.Combine(game, "empty"));
            var backup = await store.BackupAsync(instance, extraRoots: ["custom", "empty"]);
            Write(Path.Combine(game, "custom/config.txt"), "current-custom"); Write(Path.Combine(game, "empty/current.txt"), "current-empty"); instance.VersionId = "1.21.5"; store.Save(instance);
            var metadata = store.Metadata(instance); var saved = metadata + ".saved"; File.Move(metadata, saved); Directory.CreateDirectory(metadata);
            try
            {
                await Reject<Exception>(() => store.RestoreAsync(instance, backup));
                Check(File.ReadAllText(Path.Combine(game, "custom/config.txt")) == "current-custom" && File.ReadAllText(Path.Combine(game, "empty/current.txt")) == "current-empty" && instance.VersionId == "1.21.5");
                Check(store.Snapshots(instance).Any(snapshot => snapshot.Recovery && snapshot.ExtraRoots!.Count == 2));
            }
            finally { Directory.Delete(metadata); File.Move(saved, metadata); }
        });
    }
}

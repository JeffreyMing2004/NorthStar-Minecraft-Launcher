using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class DisabledContentTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Disabled content assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T error) when (typeof(T) != typeof(Exception) || error is IOException or UnauthorizedAccessException) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static void Write(string path, string value) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value); }
    private static (InstanceStore Store, GameInstance Instance, string Game) Fixture(string path)
    { var store = new InstanceStore(path); var instance = new GameInstance { Id = "disabled-fixture", Name = "Disabled fixture", VersionId = "1.21.4" }; store.Save(instance); return (store, instance, store.GameDirectory(instance)); }
    private static void Legacy(string source, InstanceStore store, GameInstance instance, string scope, params (string Path, string? Value)[] files)
    {
        var entries = new JsonArray(); long total = 0;
        foreach (var file in files)
        {
            var path = Path.Combine(source, "data", file.Path);
            if (file.Value is null) { Directory.CreateDirectory(path); entries.Add(new JsonObject { ["path"] = file.Path, ["size"] = 0 }); }
            else
            {
                Write(path, file.Value); var bytes = Encoding.UTF8.GetBytes(file.Value); total += bytes.Length;
                entries.Add(new JsonObject { ["path"] = file.Path, ["size"] = bytes.Length, ["hash"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) });
            }
        }
        Storage.Write(Path.Combine(source, "snapshot.json"), new JsonObject { ["id"] = Path.GetFileName(source), ["source"] = store.GameDirectory(instance), ["instance"] = System.Text.Json.JsonSerializer.SerializeToNode(instance, Storage.Json), ["scope"] = scope, ["bytes"] = total, ["entries"] = entries });
    }
    private static void EditRecord(string archive, Action<JsonNode> edit)
    {
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Update); var entry = zip.GetEntry("_northstar/backup.json")!; JsonNode node;
        using (var reader = new StreamReader(entry.Open())) node = JsonNode.Parse(reader.ReadToEnd())!;
        edit(node); entry.Delete(); using var writer = new StreamWriter(zip.CreateEntry("_northstar/backup.json").Open()); writer.Write(node.ToJsonString());
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("Rust disabled resource snapshots restore folders ZIP files empty packs and registry without touching other internal data", async () =>
        {
            var (store, instance, game) = Fixture(Path.Combine(root, "disabled-import")); var source = Path.Combine(root, "disabled-legacy/snapshot-valid");
            const string registry = """{"mods":{},"resources":{"resource":{"kind":"ResourcePack","file":{"path":".nscl/disabled/resourcepacks/Folder/pack.mcmeta"},"future":7}},"pack":{"files":[{"path":".nscl/disabled/resourcepacks/Folder/pack.mcmeta"}]},"future":{"keep":true}}""";
            Legacy(source, store, instance, "Instance", (".nscl/disabled", null), (".nscl/disabled/resourcepacks/Folder/pack.mcmeta", "{}"), (".nscl/disabled/resourcepacks/Empty", null), (".nscl/disabled/shaderpacks/old.zip", "old-shader"), (".nscl-content.json", registry));
            Write(Path.Combine(game, ".nscl/disabled/shaderpacks/current.zip"), "current-shader"); Write(Path.Combine(game, ".nscl/trash/keep.txt"), "keep-trash"); Write(Path.Combine(game, ".nscl/cache/keep.txt"), "keep-cache");
            var imported = await store.ImportLegacySnapshotAsync(instance, source); Check(store.Snapshots(instance).Single().DisabledContent);
            await store.RestoreAsync(instance, imported);
            Check(File.ReadAllText(Path.Combine(game, ".nscl/disabled/shaderpacks/old.zip")) == "old-shader" && !File.Exists(Path.Combine(game, ".nscl/disabled/shaderpacks/current.zip")) && Directory.Exists(Path.Combine(game, ".nscl/disabled/resourcepacks/Empty")));
            Check(File.ReadAllText(Path.Combine(game, ".nscl-content.json")) == registry && File.ReadAllText(Path.Combine(game, ".nscl/trash/keep.txt")) == "keep-trash" && File.ReadAllText(Path.Combine(game, ".nscl/cache/keep.txt")) == "keep-cache");
            Check(!Directory.Exists(Path.Combine(game, "resourcepacks")) && !Directory.Exists(Path.Combine(game, "shaderpacks")) && File.Exists(Path.Combine(source, "data/.nscl/disabled/shaderpacks/old.zip")));
            var recovery = store.Snapshots(instance).Single(snapshot => snapshot.Recovery); Check(recovery.DisabledContent);
            await store.RestoreAsync(instance, recovery.Path);
            Check(File.ReadAllText(Path.Combine(game, ".nscl/disabled/shaderpacks/current.zip")) == "current-shader" && !File.Exists(Path.Combine(game, ".nscl/disabled/shaderpacks/old.zip")));
        });
        test("full backups and clones preserve disabled resources while saves-only and old unmarked backups leave them unchanged", async () =>
        {
            var (store, instance, game) = Fixture(Path.Combine(root, "disabled-backup"));
            var old = await store.BackupAsync(instance); EditRecord(old, record => record.AsObject().Remove("disabledContent"));
            var current = Path.Combine(game, ".nscl/disabled/resourcepacks/Folder/pack.mcmeta"); Write(current, "resource"); Directory.CreateDirectory(Path.Combine(game, ".nscl/disabled/shaderpacks/Empty"));
            Write(Path.Combine(game, ".nscl/trash/private.txt"), "private"); Write(Path.Combine(game, "saves/World/level.dat"), "world");
            await store.RestoreAsync(instance, old); Check(File.ReadAllText(current) == "resource");
            Write(Path.Combine(game, "saves/World/level.dat"), "world");
            var automatic = await store.BackupAsync(instance, automatic: true); Check(!store.Snapshots(instance).Single(snapshot => snapshot.Path == automatic).DisabledContent);
            Write(current, "current-resource"); await store.RestoreAsync(instance, automatic); Check(File.ReadAllText(current) == "current-resource");
            var backup = await store.BackupAsync(instance);
            using (var zip = ZipFile.OpenRead(backup)) Check(zip.GetEntry(".nscl/disabled/resourcepacks/Folder/pack.mcmeta") is not null && zip.GetEntry(".nscl/trash/private.txt") is null);
            var copy = await store.CloneAsync(instance, "Disabled copy", options: new(false, false, false)); var copied = store.GameDirectory(copy);
            Check(File.ReadAllText(Path.Combine(copied, ".nscl/disabled/resourcepacks/Folder/pack.mcmeta")) == "current-resource" && Directory.Exists(Path.Combine(copied, ".nscl/disabled/shaderpacks/Empty")) && !Directory.Exists(Path.Combine(copied, "saves")) && !Directory.Exists(Path.Combine(copied, ".nscl/trash")));
        });
        test("disabled content rejects other internal paths invalid categories file roots and saves-only scope before publishing", async () =>
        {
            var (store, instance, game) = Fixture(Path.Combine(root, "disabled-invalid")); var index = 0;
            foreach (var relative in new[] { ".nscl/trash/secret.txt", ".nscl/disabled/private.json", ".nscl/disabled/mods/a.jar", ".nscl/disabled/resourcepacks", ".nscl/disabled" })
            {
                var source = Path.Combine(root, "disabled-invalid-legacy", "snapshot-" + index++); Legacy(source, store, instance, "Instance", (relative, "bad"));
                await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, source));
            }
            var saves = Path.Combine(root, "disabled-invalid-legacy/snapshot-saves"); Legacy(saves, store, instance, "Saves", (".nscl/disabled/shaderpacks/a.zip", "shader"));
            await Reject<InvalidDataException>(() => store.ImportLegacySnapshotAsync(instance, saves)); Check(store.Backups(instance).Count == 0);
            var bad = await store.BackupAsync(instance); EditRecord(bad, record => record["scope"] = "saves");
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, bad));
            var unmarked = await store.BackupAsync(instance); EditRecord(unmarked, record => record.AsObject().Remove("disabledContent"));
            using (var zip = ZipFile.Open(unmarked, ZipArchiveMode.Update)) { using var writer = new StreamWriter(zip.CreateEntry(".nscl/disabled/shaderpacks/injected.zip").Open()); writer.Write("injected"); }
            await Reject<InvalidDataException>(() => store.RestoreAsync(instance, unmarked)); Check(!File.Exists(Path.Combine(game, ".nscl/disabled/shaderpacks/injected.zip")));
        });
        test("disabled resource restore rolls back file moves and version when instance metadata cannot be published", async () =>
        {
            var (store, instance, game) = Fixture(Path.Combine(root, "disabled-rollback")); var resource = Path.Combine(game, ".nscl/disabled/shaderpacks/a.zip"); Write(resource, "old");
            var backup = await store.BackupAsync(instance); Write(resource, "current"); Write(Path.Combine(game, ".nscl/trash/keep.txt"), "keep"); instance.VersionId = "1.21.5"; store.Save(instance);
            var metadata = store.Metadata(instance); var saved = metadata + ".saved"; File.Move(metadata, saved); Directory.CreateDirectory(metadata);
            try
            {
                await Reject<Exception>(() => store.RestoreAsync(instance, backup)); Check(File.ReadAllText(resource) == "current" && File.ReadAllText(Path.Combine(game, ".nscl/trash/keep.txt")) == "keep" && instance.VersionId == "1.21.5");
                Check(store.Snapshots(instance).Any(snapshot => snapshot.Recovery && snapshot.DisabledContent));
            }
            finally { Directory.Delete(metadata); File.Move(saved, metadata); }
        });
    }
}

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class ManagedContentTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Managed content assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    internal static JsonObject Mod(string project, string path, byte[] bytes, params (string Project, string Type)[] dependencies) => new()
    {
        ["version"] = new JsonObject { ["project_id"] = project, ["id"] = project + "-v1", ["name"] = project, ["version_number"] = "1.0", ["game_versions"] = new JsonArray("1.21.4"), ["loaders"] = new JsonArray("fabric"), ["dependencies"] = new JsonArray(dependencies.Select(dep => (JsonNode)new JsonObject { ["project_id"] = dep.Project, ["dependency_type"] = dep.Type }).ToArray()) },
        ["file"] = new JsonObject { ["path"] = path, ["size"] = bytes.Length, ["hashes"] = new JsonObject { ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) } }
    };
    private static (GameInstance Instance, string Game) Prepare(LauncherWorkspace workspace)
    {
        workspace.Settings.GameDirectory = Path.Combine(workspace.DataDirectory, "game");
        var instance = new GameInstance { Id = "managed", Name = "Managed", VersionId = "1.21.4", Loader = "Fabric" }; workspace.Instances.Save(instance);
        Storage.Write(Path.Combine(workspace.Settings.GameDirectory, "versions/1.21.4/1.21.4.json"), JsonNode.Parse("""{"id":"1.21.4","libraries":[]}"""));
        var game = workspace.Instances.GameDirectory(instance); Directory.CreateDirectory(Path.Combine(game, "mods"));
        File.WriteAllBytes(Path.Combine(game, "mods", "api.jar"), [1, 2, 3]); File.WriteAllBytes(Path.Combine(game, "mods", "client.jar"), [4, 5, 6]);
        var mods = new JsonObject { ["api"] = Mod("api", "mods/api.jar", [1, 2, 3]), ["client"] = Mod("client", "mods/client.jar", [4, 5, 6], ("api", "required")) };
        Storage.Write(Path.Combine(game, ".nscl-content.json"), new JsonObject { ["mods"] = mods, ["pinned"] = new JsonArray("api"), ["pack_mods"] = new JsonArray("client"), ["future"] = new JsonObject { ["keep"] = true }, ["resources"] = new JsonObject(), ["pack"] = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = "mods/client.jar" }), ["name"] = "Fixture" } });
        return (instance, game);
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("Rust registry adopts locks flags and project dependencies without losing unknown fields", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "managed-adopt"), new DenyVault()); var (instance, game) = Prepare(workspace);
            var service = new ManagedContentService(workspace); var list = await service.ListAsync(instance);
            Check(list.Count == 2 && list.Single(m => m.ProjectId == "api") is { Locked: true, Intact: true } && list.Single(m => m.ProjectId == "client").PackOwned);
            Check((await service.CheckAsync(instance)).Errors.Count == 0);
            Check(service.SetLocked(instance, Path.Combine(game, "mods", "api.jar"), false));
            Check(!service.IsLocked(instance, Path.Combine(game, "mods", "api.jar")));
            var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(game, ".nscl-content.json")))!; Check(saved["future"]!["keep"]!.GetValue<bool>() && saved["resources"] is JsonObject && saved["pack"]!["name"]!.GetValue<string>() == "Fixture");
            await Reject<InvalidOperationException>(() => service.PlanRemovalAsync(instance, ["api"]));
            await Reject<InvalidOperationException>(() => service.SetEnabledAsync(instance, Path.Combine(game, "mods", "api.jar"), false));
            Check(File.Exists(Path.Combine(game, "mods", "api.jar")));
            await service.SetEnabledAsync(instance, Path.Combine(game, "mods", "client.jar"), false);
            Check((await service.ListAsync(instance)).Single(m => m.ProjectId == "client") is { Enabled: false, Intact: true });
            Check(File.Exists(Path.Combine(game, "mods", "client.jar.disabled")));
        });
        test("managed removal creates backup recycles files and atomically preserves unrelated registry fields", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "managed-remove"), new DenyVault()); var (instance, game) = Prepare(workspace);
            var service = new ManagedContentService(workspace); var plan = await service.PlanRemovalAsync(instance, ["api", "client"]);
            var trash = await service.RemoveAsync(instance, plan);
            Check(!File.Exists(Path.Combine(game, "mods", "api.jar")) && File.ReadAllBytes(Path.Combine(trash, "mods", "client.jar")).SequenceEqual(new byte[] { 4, 5, 6 }));
            Check(workspace.Instances.Backups(instance).Count == 1 && (await service.ListAsync(instance)).Count == 0);
            var record = JsonNode.Parse(File.ReadAllText(Path.Combine(game, ".nscl-content.json")))!;
            Check(record["future"]!["keep"]!.GetValue<bool>() && record["pinned"]!.AsArray().Count == 0 && record["pack_mods"]!.AsArray().Count == 0 && record["pack"]!["files"]!.AsArray().Count == 0);
        });
        test("managed removal rejects changed files stale registry and changed root before moving content", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "managed-stale"), new DenyVault()); var (instance, game) = Prepare(workspace);
            var service = new ManagedContentService(workspace); var plan = await service.PlanRemovalAsync(instance, ["client"]);
            var client = Path.Combine(game, "mods", "client.jar"); File.WriteAllText(client, "user-modified");
            await Reject<IOException>(() => service.SetEnabledAsync(instance, client, false));
            await Reject<IOException>(() => service.RemoveAsync(instance, plan)); Check(File.ReadAllText(client) == "user-modified");
            File.WriteAllBytes(client, [4, 5, 6]); service.SetLocked(instance, client, true);
            await Reject<IOException>(() => service.RemoveAsync(instance, plan)); Check(File.Exists(client));
            var fresh = await service.PlanRemovalAsync(instance, ["client"]);
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); await Reject<OperationCanceledException>(() => service.RemoveAsync(instance, fresh, cancel.Token));
            workspace.Settings.GameDirectory = Path.Combine(root, "different-root"); await Reject<InvalidOperationException>(() => service.RemoveAsync(instance, fresh));
            Check(File.Exists(client));
        });
        test("managed audit reports wrong target dependencies conflicts and file tampering and rejects unsafe registry", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "managed-audit"), new DenyVault()); var (instance, game) = Prepare(workspace);
            var path = Path.Combine(game, ".nscl-content.json"); var record = JsonNode.Parse(File.ReadAllText(path))!;
            record["mods"]!["api"]!["version"]!["game_versions"] = new JsonArray("1.20.1");
            record["mods"]!["api"]!["version"]!["loaders"] = new JsonArray("forge");
            record["mods"]!["api"]!["version"]!["dependencies"] = new JsonArray(new JsonObject { ["project_id"] = "client", ["dependency_type"] = "incompatible" });
            Storage.Write(path, record); File.WriteAllText(Path.Combine(game, "mods", "client.jar"), "changed");
            var service = new ManagedContentService(workspace); var audit = await service.CheckAsync(instance); Check(audit.Errors.Count >= 4);
            record["mods"]!["api"]!["file"]!["path"] = "mods/../../escape.jar"; Storage.Write(path, record);
            await Reject<InvalidDataException>(() => service.ListAsync(instance));
            record["mods"]!["api"]!["file"]!["path"] = "mods/client.jar"; Storage.Write(path, record);
            await Reject<InvalidDataException>(() => service.ListAsync(instance));
        });
        test("failed registry publication rolls back recycled mod files and preserves original record", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "managed-rollback"), new DenyVault()); var (instance, game) = Prepare(workspace);
            var service = new ManagedContentService(workspace); var plan = await service.PlanRemovalAsync(instance, ["client"]);
            var registry = Path.Combine(game, ".nscl-content.json"); var before = File.ReadAllText(registry);
            using (var held = new FileStream(registry, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var rejected = false;
                try { await service.RemoveAsync(instance, plan); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { rejected = true; }
                Check(rejected);
            }
            Check(File.Exists(Path.Combine(game, "mods", "client.jar")) && File.ReadAllText(registry) == before && (await service.ListAsync(instance)).Count == 2);
        });
    }
}

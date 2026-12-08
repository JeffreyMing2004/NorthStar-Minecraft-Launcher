using System.IO.Compression;
using System.Text.Json;
using NorthStar.Core;

internal static class GameDirectoryTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Game directory regression assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static GameInstance Instance(string name = "Fixture") => new() { Id = "same-instance", Name = name, VersionId = "1.21.4" };
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("game directory normalization finds nested Minecraft and rejects relative paths and files", async () =>
        {
            var parent = Path.Combine(root, "directory-normalization"); var nested = Path.Combine(parent, ".minecraft"); Directory.CreateDirectory(nested);
            Check(GameDirectories.Normalize("\"" + parent + "\"") == nested);
            Check(GameDirectories.Same(nested, nested.ToUpperInvariant() + Path.DirectorySeparatorChar));
            Check(GameDirectories.List(new LauncherSettings { GameDirectory = parent, GameDirectories = [nested, nested.ToUpperInvariant()] }).Count == 1);
            var config = Path.Combine(root, "directory-nested-startup-config");
            Storage.Write(Path.Combine(config, "settings.json"), new LauncherSettings { GameDirectory = parent });
            new InstanceStore(nested).Save(Instance());
            using (var loaded = new LauncherWorkspace(config, new DenyVault())) Check(loaded.Settings.GameDirectory == nested && loaded.Instances.List().Count == 1);
            await Reject<ArgumentException>(() => Task.FromResult(GameDirectories.Normalize("relative/games")));
            var file = Path.Combine(parent, "file.txt"); File.WriteAllText(file, "keep");
            await Reject<IOException>(() => Task.FromResult(GameDirectories.Normalize(file)));
            Check(File.ReadAllText(file) == "keep");
        });
        test("switching game directories preserves independent instance selections across reload without moving files", () =>
        {
            var config = Path.Combine(root, "directory-switch-config");
            var a = Path.Combine(root, "directory-switch-a"); var b = Path.Combine(root, "directory-switch-b");
            using (var workspace = new LauncherWorkspace(config, new DenyVault()))
            {
                workspace.Settings.GameDirectory = a;
                workspace.Instances.Save(Instance("Root A"));
                var selectedA = new GameInstance { Id = "selected-a", Name = "A selection", VersionId = "1.21.4" }; workspace.Instances.Save(selectedA);
                workspace.Settings.SelectedInstance = selectedA.Id; workspace.Save();
                var storeB = new InstanceStore(b); storeB.Save(Instance("Root B"));
                var selectedB = new GameInstance { Id = "selected-b", Name = "B selection", VersionId = "1.21.4" }; storeB.Save(selectedB);
                var sentinelA = Path.Combine(workspace.Instances.GameDirectory(selectedA), "options.txt"); File.WriteAllText(sentinelA, "A settings");
                workspace.SwitchGameDirectory(b);
                Check(workspace.Instances.List().Single(i => i.Id == "same-instance").Name == "Root B");
                workspace.Settings.SelectedInstance = selectedB.Id; workspace.Save();
                workspace.SwitchGameDirectory(a); Check(workspace.Settings.SelectedInstance == selectedA.Id);
                Check(workspace.Instances.List().Single(i => i.Id == "same-instance").Name == "Root A" && File.ReadAllText(sentinelA) == "A settings");
                Check(GameDirectories.List(workspace.Settings).Count == 2);
            }
            using var loaded = new LauncherWorkspace(config, new DenyVault());
            Check(loaded.Settings.SelectedInstance == "selected-a");
            loaded.SwitchGameDirectory(b); Check(loaded.Settings.SelectedInstance == "selected-b");
            return Task.CompletedTask;
        });
        test("forgetting a directory only removes its catalog entry and failed switches preserve current settings", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "directory-failure-config"), new DenyVault());
            var a = Path.Combine(root, "directory-failure-a"); var b = Path.Combine(root, "directory-failure-b");
            workspace.Settings.GameDirectory = a; workspace.Instances.Save(Instance()); workspace.Save();
            workspace.SwitchGameDirectory(b); workspace.SwitchGameDirectory(a);
            await Reject<InvalidOperationException>(() => { workspace.ForgetGameDirectory(a); return Task.CompletedTask; });
            workspace.ForgetGameDirectory(b);
            Check(Directory.Exists(b) && GameDirectories.List(workspace.Settings).Count == 1);
            var corrupted = Path.Combine(root, "directory-failure-corrupt");
            var store = new InstanceStore(corrupted); store.Save(Instance()); File.WriteAllText(store.Metadata(Instance()), "{broken");
            var before = File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json"));
            await Reject<JsonException>(() => { workspace.SwitchGameDirectory(corrupted); return Task.CompletedTask; });
            Check(workspace.Settings.GameDirectory == a && File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json")) == before);
            await Reject<ArgumentException>(() => { workspace.SwitchGameDirectory("relative"); return Task.CompletedTask; });
            Check(workspace.Instances.List().Single().Id == "same-instance");
        });
        test("installation root mismatch stops before network or instance writes", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "directory-install-config"), new DenyVault());
            var a = Path.Combine(root, "directory-install-a"); var b = Path.Combine(root, "directory-install-b");
            workspace.Settings.GameDirectory = a; workspace.Save();
            await Reject<InvalidOperationException>(() => workspace.InstallAsync(new("fixture", "release", "https://fixture.invalid/must-not-request", "", ""), "Fixture", "原版", null, expectedGameDirectory: b));
            Check(!Directory.Exists(Path.Combine(a, "versions")) && !Directory.Exists(b));
        });
        test("Rust directory catalog imports nested Minecraft and deduplicates without creating inactive paths", async () =>
        {
            var source = Path.Combine(root, "directory-legacy-source");
            var parent = Path.Combine(root, "directory-legacy-parent"); var nested = Path.Combine(parent, ".minecraft"); Directory.CreateDirectory(nested);
            var inactive = Path.Combine(root, "directory-legacy-inactive");
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { game_directory = parent, game_directories = new[] { parent, nested.ToUpperInvariant(), inactive }, selected_instance = "legacy-selection" });
            using var workspace = new LauncherWorkspace(Path.Combine(root, "directory-legacy-config"), new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "directory-legacy-current"); workspace.Save();
            LegacyImport.Import(workspace, source);
            Check(workspace.Settings.GameDirectory == nested && GameDirectories.List(workspace.Settings).Count == 3 && workspace.Settings.SelectedInstance == "legacy-selection");
            Check(!Directory.Exists(inactive));
            var before = File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json"));
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { game_directory = parent, game_directories = new[] { "relative/path" } });
            await Reject<ArgumentException>(() => { LegacyImport.Import(workspace, source); return Task.CompletedTask; });
            Check(File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json")) == before);
        });
        test("mod locks with identical instance ids stay in their game directory and old locks bind once", () =>
        {
            var config = Path.Combine(root, "directory-lock-config"); var a = Path.Combine(root, "directory-lock-a"); var b = Path.Combine(root, "directory-lock-b");
            Storage.Write(Path.Combine(config, "settings.json"), new LauncherSettings { GameDirectory = a });
            Storage.Write(Path.Combine(config, "mod-locks/same-instance.json"), new[] { "fixture.jar" });
            void Prepare(string directory)
            {
                var store = new InstanceStore(directory); var instance = Instance(); store.Save(instance);
                var mods = Path.Combine(store.GameDirectory(instance), "mods"); Directory.CreateDirectory(mods);
                using var zip = ZipFile.Open(Path.Combine(mods, "fixture.jar"), ZipArchiveMode.Create);
                using var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()); writer.Write("""{"id":"fixture","version":"1.0"}""");
            }
            Prepare(a); Prepare(b);
            using (var workspace = new LauncherWorkspace(config, new DenyVault()))
            {
                var local = new LocalContentService(workspace); Check(local.List(Instance()).Single().Locked);
                workspace.SwitchGameDirectory(b); Check(!local.List(Instance()).Single().Locked);
            }
            using var reloaded = new LauncherWorkspace(config, new DenyVault());
            var service = new LocalContentService(reloaded); Check(!service.List(Instance()).Single().Locked);
            reloaded.SwitchGameDirectory(a); Check(service.List(Instance()).Single().Locked);
            service.SetLocked(Instance(), service.List(Instance()).Single(), false);
            using var again = new LauncherWorkspace(config, new DenyVault());
            Check(!new LocalContentService(again).List(Instance()).Single().Locked);
            return Task.CompletedTask;
        });
    }
}

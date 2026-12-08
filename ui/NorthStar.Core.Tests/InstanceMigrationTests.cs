using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class InstanceMigrationTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Instance migration assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T error) when (typeof(T) != typeof(Exception) || error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OperationCanceledException) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private sealed class ProgressAction(Action<DownloadProgress> action) : IProgress<DownloadProgress> { public void Report(DownloadProgress value) => action(value); }
    private sealed class Fixture : IDisposable
    {
        public LauncherWorkspace Workspace { get; }
        public string Source { get; }
        public string Target => Workspace.Settings.GameDirectory;
        public InstanceStore Store { get; }
        public GameInstance Instance { get; }
        public string Game => Store.GameDirectory(Instance);
        public string Client => Path.Combine(Source, "versions/base/base.jar");
        public Fixture(string root, string isolation = "isolated")
        {
            Source = Path.Combine(root, "source 游戏"); Store = new(Source);
            Workspace = new(Path.Combine(root, "config"), new DenyVault(), new RequestHandler(_ => throw new Exception("Migration must never download")));
            Workspace.Settings.GameDirectory = Path.Combine(root, "target 游戏");
            Instance = new() { Id = "source-instance", Name = "来源实例", VersionId = "child", Isolation = isolation, Group = "Custom", Memory = 4096, Launch = new LaunchOptions { JvmArguments = ["-Dfixture=value with spaces"], Fullscreen = true }, Pinned = true, JavaPath = "fixture-java.exe" };
            Store.Save(Instance);
            JsonObject Artifact(string relative, byte[] bytes)
            {
                var path = Path.Combine(Source, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes);
                return new JsonObject { ["url"] = "https://fixture.invalid/" + relative, ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(bytes)), ["size"] = bytes.Length };
            }
            var client = Artifact("versions/base/base.jar", [1, 2, 3]);
            var lib = Artifact("libraries/fixture/library.jar", [4, 5, 6]); lib["path"] = "fixture/library.jar";
            var assetBytes = new byte[] { 7, 8, 9 }; var hash = Convert.ToHexStringLower(SHA1.HashData(assetBytes));
            Artifact($"assets/objects/{hash[..2]}/{hash}", assetBytes);
            var index = new JsonObject { ["objects"] = new JsonObject { ["fixture.txt"] = new JsonObject { ["hash"] = hash, ["size"] = 3 } } };
            var assetIndex = Artifact("assets/indexes/fixture.json", System.Text.Encoding.UTF8.GetBytes(index.ToJsonString())); assetIndex["id"] = "fixture";
            Storage.Write(Path.Combine(Source, "versions/base/base.json"), new JsonObject { ["id"] = "base", ["mainClass"] = "FixtureMain", ["downloads"] = new JsonObject { ["client"] = client }, ["assetIndex"] = assetIndex, ["libraries"] = new JsonArray(new JsonObject { ["name"] = "fixture:library:1", ["downloads"] = new JsonObject { ["artifact"] = lib } }) });
            Storage.Write(Path.Combine(Source, "versions/child/child.json"), new JsonObject { ["id"] = "child", ["inheritsFrom"] = "base" });
            foreach (var relative in new[] { "saves/World/level.dat", "screenshots/old.png", "config/settings.txt", "custom/override.txt", "logs/private.log", "cache/private.txt", "servers.dat" })
            { var path = Path.Combine(Game, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, relative); }
            Directory.CreateDirectory(Path.Combine(Game, "saves/Empty"));
            File.SetLastWriteTimeUtc(Path.Combine(Game, "screenshots/old.png"), DateTimeOffset.FromUnixTimeSeconds(1600000000).UtcDateTime);
            Storage.Write(Path.Combine(Game, ".nscl-pack.json"), new PackReceipt("Fixture", "1", new() { ["custom/override.txt"] = "fixture-hash" }));
            File.WriteAllText(Path.Combine(Source, "accounts.json"), "private-account");
        }
        public InstanceMigrationService Service => new(Workspace);
        public Task<InstanceMigrationPlan> Prepare() => Service.PrepareAsync(Source, Instance);
        public void Dispose() => Workspace.Dispose();
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("cross directory migration copies selected inherited runtime content custom pack roots timestamps and empty worlds without modifying source", async () =>
        {
            using var fixture = new Fixture(Path.Combine(root, "migration-copy"));
            var disabled = Path.Combine(fixture.Game, ".nscl/disabled/resourcepacks/Folder/pack.mcmeta"); Directory.CreateDirectory(Path.GetDirectoryName(disabled)!); File.WriteAllText(disabled, "disabled-resource");
            Storage.Write(Path.Combine(fixture.Game, ".nscl-content.json"), new JsonObject { ["pack"] = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = ".nscl/disabled/resourcepacks/Folder/pack.mcmeta" }) } });
            var internalFile = Path.Combine(fixture.Game, ".nscl/trash/private.txt"); Directory.CreateDirectory(Path.GetDirectoryName(internalFile)!); File.WriteAllText(internalFile, "private");
            var preview = await fixture.Prepare(); Check(preview.RuntimeFiles == 6 && preview.ContentFiles >= 6 && preview.Bytes > 0 && !Directory.Exists(fixture.Target));
            var copy = await fixture.Service.ApplyAsync(preview); var target = fixture.Workspace.Instances.GameDirectory(copy);
            Check(copy.Id != fixture.Instance.Id && copy.Isolation == "isolated" && copy.GamePath is null && !copy.Pinned && copy.Memory == 4096 && copy.Launch?.Fullscreen == true && copy.Group == "Custom");
            foreach (var relative in new[] { "saves/World/level.dat", "screenshots/old.png", "config/settings.txt", "custom/override.txt", "servers.dat" }) Check(File.ReadAllText(Path.Combine(target, relative)) == relative && File.ReadAllText(Path.Combine(fixture.Game, relative)) == relative);
            Check(Directory.Exists(Path.Combine(target, "saves/Empty")) && File.GetLastWriteTimeUtc(Path.Combine(target, "screenshots/old.png")) == File.GetLastWriteTimeUtc(Path.Combine(fixture.Game, "screenshots/old.png")));
            Check(!Directory.Exists(Path.Combine(target, "logs")) && !Directory.Exists(Path.Combine(target, "cache")) && !File.Exists(Path.Combine(fixture.Target, "accounts.json")));
            Check(File.ReadAllBytes(Path.Combine(fixture.Target, "versions/base/base.jar")).SequenceEqual(File.ReadAllBytes(fixture.Client)));
            Check(fixture.Workspace.Minecraft.ReadVersion(copy.VersionId)["mainClass"]!.GetValue<string>() == "FixtureMain");
            Check(File.ReadAllText(Path.Combine(target, ".nscl/disabled/resourcepacks/Folder/pack.mcmeta")) == "disabled-resource" && !Directory.Exists(Path.Combine(target, ".nscl/trash")));
            Check(!Directory.EnumerateDirectories(Path.Combine(fixture.Target, ".nscl/import-stage")).Any());
        });
        test("migration supports shared and version sources and reuses identical target runtime without replacing files", async () =>
        {
            foreach (var isolation in new[] { "shared", "version" })
            {
                using var fixture = new Fixture(Path.Combine(root, "migration-" + isolation), isolation);
                var existing = Path.Combine(fixture.Target, "versions/base/base.jar"); Directory.CreateDirectory(Path.GetDirectoryName(existing)!); File.Copy(fixture.Client, existing);
                File.SetLastWriteTimeUtc(existing, DateTimeOffset.FromUnixTimeSeconds(1500000000).UtcDateTime); var time = File.GetLastWriteTimeUtc(existing);
                var plan = await fixture.Prepare(); var copy = await fixture.Service.ApplyAsync(plan);
                Check(copy.Isolation == "isolated" && File.GetLastWriteTimeUtc(existing) == time && File.Exists(Path.Combine(fixture.Game, "saves/World/level.dat")));
            }
        });
        test("migration recognizes standard Minecraft shared content for synthesized versions without isolated content", async () =>
        {
            using var fixture = new Fixture(Path.Combine(root, "migration-standard-layout"), "shared");
            fixture.Store.Delete(fixture.Store.PlanDeletion(fixture.Instance));
            var external = InstanceMigrationService.Scan(fixture.Source).Single(instance => instance.VersionId == "child");
            var plan = await fixture.Service.PrepareAsync(fixture.Source, external); Check(plan.SourceGame == fixture.Source);
            var copy = await fixture.Service.ApplyAsync(plan);
            Check(File.ReadAllText(Path.Combine(fixture.Workspace.Instances.GameDirectory(copy), "saves/World/level.dat")) == "saves/World/level.dat");
        });
        test("migration rejects stale file contents new files changed instance metadata conflicting target and nested roots before publication", async () =>
        {
            foreach (var mode in new[] { "file", "new-file", "metadata", "conflict", "root" })
            {
                using var fixture = new Fixture(Path.Combine(root, "migration-stale-" + mode)); var plan = await fixture.Prepare();
                if (mode == "file")
                {
                    var path = Path.Combine(fixture.Game, "config/settings.txt"); var oldTime = File.GetLastWriteTimeUtc(path); var bytes = File.ReadAllBytes(path); bytes[0] ^= 1; File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, oldTime);
                }
                if (mode == "new-file") File.WriteAllText(Path.Combine(fixture.Game, "config/new.txt"), "new");
                if (mode == "metadata") { fixture.Instance.Name = "Changed"; fixture.Store.Save(fixture.Instance); }
                if (mode == "conflict") { var path = Path.Combine(fixture.Target, "versions/base/base.jar"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "conflict"); }
                if (mode == "root") fixture.Workspace.Settings.GameDirectory = Path.Combine(root, "migration-another-root");
                await Reject<Exception>(() => fixture.Service.ApplyAsync(plan));
                Check(!Directory.Exists(Path.Combine(plan.Target, "instances", plan.InstanceId)));
                if (mode == "conflict") Check(File.ReadAllText(Path.Combine(plan.Target, "versions/base/base.jar")) == "conflict");
            }
            using var nested = new Fixture(Path.Combine(root, "migration-nested"));
            nested.Workspace.Settings.GameDirectory = Path.Combine(nested.Source, "nested"); await Reject<InvalidOperationException>(() => nested.Prepare());
            nested.Workspace.Settings.GameDirectory = Path.GetDirectoryName(nested.Source)!; await Reject<InvalidOperationException>(() => nested.Prepare());
        });
        test("migration cancellation and interrupted runtime publication roll back only new files and never publish an instance", async () =>
        {
            foreach (var mode in new[] { "pre-cancel", "copy-cancel", "copy-source-change", "publish-cancel", "publish-conflict" })
            {
                using var fixture = new Fixture(Path.Combine(root, "migration-rollback-" + mode)); var plan = await fixture.Prepare(); using var cancel = new CancellationTokenSource();
                if (mode == "pre-cancel") cancel.Cancel();
                var injected = false;
                var progress = new ProgressAction(value =>
                {
                    if (mode == "copy-cancel" && value.Stage == "复制迁入文件") cancel.Cancel();
                    if (mode == "copy-source-change" && value.Stage == "复制迁入文件") File.WriteAllText(Path.Combine(fixture.Game, "config/late.txt"), "source changed during copy");
                    if (value.Stage != "发布迁入运行文件" || injected) return; injected = true;
                    if (mode == "publish-cancel") cancel.Cancel();
                    if (mode == "publish-conflict") { var path = Path.Combine(fixture.Target, "libraries/fixture/library.jar"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "concurrent-file"); }
                });
                await Reject<Exception>(() => fixture.Service.ApplyAsync(plan, progress, cancel.Token));
                Check(!Directory.Exists(Path.Combine(plan.Target, "instances", plan.InstanceId)) && File.Exists(fixture.Client));
                Check(!File.Exists(Path.Combine(plan.Target, "assets/indexes/fixture.json")));
                if (mode == "publish-conflict") Check(File.ReadAllText(Path.Combine(plan.Target, "libraries/fixture/library.jar")) == "concurrent-file");
            }
        });
        test("migration refuses broken source runtime external game paths unsafe pack roots and junctions without writing target", async () =>
        {
            foreach (var mode in new[] { "runtime", "external", "pack", "old-disabled", "junction", "scan-junction" })
            {
                using var fixture = new Fixture(Path.Combine(root, "migration-invalid-" + mode)); string? link = null;
                if (mode == "runtime") File.WriteAllBytes(fixture.Client, [9, 9, 9]);
                if (mode == "external") { fixture.Instance.GamePath = Path.Combine(root, "migration-outside"); fixture.Store.Save(fixture.Instance); }
                if (mode == "pack") Storage.Write(Path.Combine(fixture.Game, ".nscl-pack.json"), new PackReceipt("Bad", "1", new() { ["accounts.json"] = "bad" }));
                if (mode == "old-disabled") { var disabled = Path.Combine(fixture.Game, ".nscl/disabled"); Directory.CreateDirectory(disabled); File.WriteAllText(Path.Combine(disabled, "old.jar"), "old mod"); }
                if (mode is "junction" or "scan-junction")
                {
                    if (!OperatingSystem.IsWindows()) continue;
                    var outside = Path.Combine(root, "migration-junction-outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
                    link = mode == "junction" ? Path.Combine(fixture.Game, "config/linked") : Path.Combine(fixture.Source, "instances/linked");
                    var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:NSCL_MIGRATION_LINK -Value $env:NSCL_MIGRATION_TARGET | Out-Null" }) start.ArgumentList.Add(arg);
                    start.Environment["NSCL_MIGRATION_LINK"] = link; start.Environment["NSCL_MIGRATION_TARGET"] = outside;
                    using var process = Process.Start(start)!; await process.WaitForExitAsync(); Check(process.ExitCode == 0);
                }
                try { await Reject<Exception>(() => fixture.Prepare()); Check(!Directory.Exists(fixture.Target)); }
                finally { if (link is not null) Directory.Delete(link); }
            }
        });
    }
}

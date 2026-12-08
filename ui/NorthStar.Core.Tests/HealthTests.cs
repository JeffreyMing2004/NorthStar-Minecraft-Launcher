using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class HealthTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Health report assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA1.HashData(data));
    private sealed class Fixture : IDisposable
    {
        public LauncherWorkspace Workspace { get; }
        public GameInstance Instance { get; }
        public Dictionary<string, byte[]> Downloads { get; } = [];
        public int Requests;
        public string Root => Workspace.Settings.GameDirectory;
        public string Client => Path.Combine(Root, "versions/health/health.jar");
        public string Metadata => Path.Combine(Root, "versions/health/health.json");
        public string Index => Path.Combine(Root, "assets/indexes/fixture.json");
        public Fixture(string path)
        {
            Workspace = new(path, new DenyVault(), new RequestHandler(request =>
            {
                Requests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Downloads[request.RequestUri!.AbsoluteUri]) };
            }));
            Workspace.Settings.GameDirectory = Path.Combine(path, "games"); Workspace.Settings.SourceIndex = 1;
            Workspace.Settings.AutoJava = false; Workspace.Settings.JavaPath = Path.Combine(path, "missing-java.exe");
            Workspace.Settings.AutoMemory = false; Workspace.Settings.MemoryGiB = 1;
            Instance = new GameInstance { Id = "health-instance", Name = "Health instance", VersionId = "health" }; Workspace.Instances.Save(Instance); Workspace.Save();
            JsonObject File(string name, byte[] data, string relative)
            {
                var url = "https://fixture.invalid/" + name; Downloads[url] = data;
                var target = Path.Combine(Root, relative); Directory.CreateDirectory(Path.GetDirectoryName(target)!); System.IO.File.WriteAllBytes(target, data);
                return new JsonObject { ["url"] = url, ["sha1"] = Sha(data), ["size"] = data.Length };
            }
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true)) { using var writer = new StreamWriter(zip.CreateEntry("fixture.dll").Open()); writer.Write("native"); }
            var asset = new byte[] { 10, 11, 12 }; var hash = Sha(asset);
            File("asset", asset, $"assets/objects/{hash[..2]}/{hash}"); Downloads[$"https://resources.download.minecraft.net/{hash[..2]}/{hash}"] = asset;
            var indexBytes = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["objects"] = new JsonObject { ["fixture.txt"] = new JsonObject { ["hash"] = hash, ["size"] = asset.Length } } }.ToJsonString());
            var library = File("library", [4, 5, 6], "libraries/fixture/library.jar"); library["path"] = "fixture/library.jar";
            var native = File("native", stream.ToArray(), "libraries/fixture/native.jar"); native["path"] = "fixture/native.jar";
            var index = File("index", indexBytes, "assets/indexes/fixture.json"); index["id"] = "fixture";
            var logging = File("log", [7, 8, 9], "assets/log_configs/fixture.xml"); logging["id"] = "fixture.xml";
            Storage.Write(Metadata, new JsonObject
            {
                ["id"] = "health", ["mainClass"] = "FixtureMain", ["javaVersion"] = new JsonObject { ["majorVersion"] = 17 },
                ["downloads"] = new JsonObject { ["client"] = File("client", [1, 2, 3], "versions/health/health.jar") },
                ["libraries"] = new JsonArray(new JsonObject { ["name"] = "fixture:library:1", ["downloads"] = new JsonObject { ["artifact"] = library } }, new JsonObject { ["name"] = "fixture:native:1", ["natives"] = new JsonObject { ["windows"] = "natives-windows" }, ["downloads"] = new JsonObject { ["classifiers"] = new JsonObject { ["natives-windows"] = native } } }),
                ["assetIndex"] = index, ["logging"] = new JsonObject { ["client"] = new JsonObject { ["file"] = logging } }
            });
        }
        public void Dispose() => Workspace.Dispose();
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("health inspection verifies runtime native archives assets and logging offline without credentials or downloads", async () =>
        {
            using var fixture = new Fixture(Path.Combine(root, "health-offline"));
            fixture.Workspace.Settings.JavaPath = (await MinecraftService.DiscoverJavaAsync()).First(java => java.Major == 17).Path;
            var report = await new InstanceHealthService(fixture.Workspace).InspectAsync(fixture.Instance);
            Check(report.Passed && report.Checks.Count == 6 && report.RepairPlan is null && fixture.Requests == 0);
            Check(report.Checks.Single(check => check.Title == "游戏文件完整性").Detail.Contains("6 个"));
            Check(!Directory.EnumerateFiles(fixture.Workspace.Instances.GameDirectory(fixture.Instance), ".nscl-health-*").Any());
            Check(report.Warnings.Any(warning => warning.Contains("不登录")));
        });
        test("confirmed health repair restores corrupt client index and asset files while preserving saves mods accounts and Java settings", async () =>
        {
            using var fixture = new Fixture(Path.Combine(root, "health-repair"));
            var game = fixture.Workspace.Instances.GameDirectory(fixture.Instance);
            Directory.CreateDirectory(Path.Combine(game, "saves/world")); File.WriteAllText(Path.Combine(game, "saves/world/level.dat"), "keep-world");
            Directory.CreateDirectory(Path.Combine(game, "mods")); File.WriteAllText(Path.Combine(game, "mods/keep.jar"), "keep-mod");
            var settings = File.ReadAllText(Path.Combine(fixture.Workspace.DataDirectory, "settings.json")); var accounts = File.ReadAllText(Path.Combine(fixture.Workspace.DataDirectory, "accounts.json"));
            File.WriteAllBytes(fixture.Client, [9, 9, 9]); File.WriteAllText(fixture.Index, "bad-index");
            var asset = Directory.EnumerateFiles(Path.Combine(fixture.Root, "assets/objects"), "*", SearchOption.AllDirectories).Single(); File.Delete(asset);
            var service = new InstanceHealthService(fixture.Workspace); var report = await service.InspectAsync(fixture.Instance);
            Check(!report.Passed && report.RepairPlan is not null && fixture.Requests == 0);
            var repaired = await service.RepairAsync(report.RepairPlan!);
            Check(fixture.Requests == 3 && repaired.Checks.Single(check => check.Title == "游戏文件完整性").Passed && repaired.RepairPlan is null);
            Check(File.ReadAllBytes(fixture.Client).SequenceEqual(new byte[] { 1, 2, 3 }) && File.Exists(asset) && File.Exists(Path.Combine(fixture.Root, "versions/health/natives/fixture.dll")));
            Check(File.ReadAllText(Path.Combine(game, "saves/world/level.dat")) == "keep-world" && File.ReadAllText(Path.Combine(game, "mods/keep.jar")) == "keep-mod");
            Check(File.ReadAllText(Path.Combine(fixture.Workspace.DataDirectory, "settings.json")) == settings && File.ReadAllText(Path.Combine(fixture.Workspace.DataDirectory, "accounts.json")) == accounts);
        });
        test("health repair rejects changed instance settings inherited metadata directory and cancellation before any download", async () =>
        {
            foreach (var mode in new[] { "instance", "settings", "parent", "root", "cancel" })
            {
                using var fixture = new Fixture(Path.Combine(root, "health-stale-" + mode));
                if (mode == "parent")
                {
                    var parent = Path.Combine(fixture.Root, "versions/parent/parent.json"); Directory.CreateDirectory(Path.GetDirectoryName(parent)!); File.Move(fixture.Metadata, parent);
                    Storage.Write(fixture.Metadata, new JsonObject { ["id"] = "health", ["inheritsFrom"] = "parent", ["jar"] = "health" });
                }
                File.Delete(fixture.Client);
                var service = new InstanceHealthService(fixture.Workspace); var report = await service.InspectAsync(fixture.Instance); Check(report.RepairPlan is not null);
                using var cancel = new CancellationTokenSource();
                if (mode == "instance") { fixture.Instance.Name = "Changed"; fixture.Workspace.Instances.Save(fixture.Instance); }
                if (mode == "settings") fixture.Workspace.Settings.SourceIndex = 0;
                if (mode == "parent") File.AppendAllText(Path.Combine(fixture.Root, "versions/parent/parent.json"), " ");
                if (mode == "root") fixture.Workspace.SwitchGameDirectory(Path.Combine(root, "health-new-root"));
                if (mode == "cancel") cancel.Cancel();
                if (mode == "cancel") await Reject<OperationCanceledException>(() => service.RepairAsync(report.RepairPlan!, ct: cancel.Token));
                else await Reject<InvalidOperationException>(() => service.RepairAsync(report.RepairPlan!));
                Check(fixture.Requests == 0);
            }
        });
        test("health report separates malformed metadata missing embedded files Java memory and managed mod errors without automatic repair", async () =>
        {
            using var fixture = new Fixture(Path.Combine(root, "health-failures")); var service = new InstanceHealthService(fixture.Workspace);
            fixture.Instance.Memory = 1; fixture.Workspace.Instances.Save(fixture.Instance);
            Storage.Write(Path.Combine(fixture.Workspace.Instances.GameDirectory(fixture.Instance), ".nscl-content.json"), new { mods = new { broken = new { } } });
            var report = await service.InspectAsync(fixture.Instance);
            Check(!report.Checks.Single(check => check.Title == "Java 运行环境").Passed && !report.Checks.Single(check => check.Title == "启动参数与内存").Passed && !report.Checks.Single(check => check.Title == "受管模组依赖与兼容性").Passed);
            var metadata = JsonNode.Parse(File.ReadAllText(fixture.Metadata))!; metadata["downloads"] = null; File.Delete(fixture.Client); Storage.Write(fixture.Metadata, metadata);
            report = await service.InspectAsync(fixture.Instance); Check(report.RepairPlan is null && report.Warnings.Any(warning => warning.Contains("没有下载来源")));
            File.WriteAllText(fixture.Metadata, "broken-json"); report = await service.InspectAsync(fixture.Instance);
            Check(!report.Checks.Single(check => check.Title == "版本配置").Passed && report.RepairPlan is null && fixture.Requests == 0);
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Reject<OperationCanceledException>(() => service.InspectAsync(fixture.Instance, ct: cancel.Token)); Check(fixture.Requests == 0);
        });
    }
}

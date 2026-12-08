using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NorthStar.Core;

if (args.Length == 3 && args[0] == "--relay-integration") return await RelayIntegration.RunAsync(args[1], args[2]);

var root = Path.Combine(Path.GetTempPath(), "northstar-core-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var tests = new List<(string Name, Func<Task> Run)>();
void Test(string name, Func<Task> action) => tests.Add((name, action));
void Assert(bool condition, string message = "Assertion failed") { if (!condition) throw new Exception(message); }
async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));
string PathFor(string value) => Path.Combine(root, value);
HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

Test("path traversal and Windows reserved names cannot escape the root", async () =>
{
    foreach (var path in new[] { "../x", "a/../../x", "C:/x", "/x", "a\\x", "x/CON.txt", "nul", "a/.", "trailing.", "a:stream", "x//y", "a/*" })
        await Reject<InvalidDataException>(() => Task.FromResult(Storage.Child(root, path)));
    Assert(Storage.Child(root, "mods/example.jar") == Path.GetFullPath(PathFor("mods/example.jar")));
});
Test("offline UUID matches Java nameUUIDFromBytes", () =>
{
    Assert(Storage.OfflineUuid("Notch") == "b50ad385829d3141a2167e7d7539ba7f");
    Assert(Storage.OfflineUuid("Steve") == "5627dd98e6be3c21b8a8e92344183641");
    return Task.CompletedTask;
});
Test("atomic settings survive reload and malformed data is not overwritten", async () =>
{
    var path = PathFor("settings/value.json");
    Storage.Write(path, new LauncherSettings { MemoryGiB = 7, GameDirectory = PathFor("game") });
    Assert(Storage.Read(path, () => new LauncherSettings()).MemoryGiB == 7);
    File.WriteAllText(path, "{broken");
    await Reject<JsonException>(() => Task.FromResult(Storage.Read(path, () => new LauncherSettings())));
    Assert(File.ReadAllText(path) == "{broken");
});
Test("download checksum failure preserves existing destination and removes partial files", async () =>
{
    var path = PathFor("downloads/a.jar"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "original");
    using var downloader = new Downloader(new() { SourceIndex = 1 }, new Handler(_ => new byte[] { 1, 2, 3 }));
    await Reject<IOException>(() => downloader.FileAsync(new("https://fixture.invalid/a", path, new string('0', 40))));
    Assert(File.ReadAllText(path) == "original");
    Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.part").Any());
});
Test("verified downloads are cached and corrupt files are repaired", async () =>
{
    byte[] body = [5, 4, 3, 2, 1];
    var handler = new Handler(_ => body);
    using var downloader = new Downloader(new() { SourceIndex = 1 }, handler);
    var file = new DownloadFile("https://fixture.invalid/b", PathFor("downloads/b.jar"), Sha(body), body.Length);
    await downloader.FileAsync(file); await downloader.FileAsync(file);
    Assert(handler.Count == 1);
    File.WriteAllText(file.Path, "bad"); await downloader.FileAsync(file);
    Assert(handler.Count == 2 && await Downloader.ValidAsync(file.Path, file.Hash, file.Size));
});
Test("mirror URL mapping preserves official fallback and external origins", () =>
{
    using var downloader = new Downloader(new());
    Assert(downloader.Candidates("https://libraries.minecraft.net/a/b.jar").Select(u => u.AbsoluteUri).SequenceEqual(new[] { "https://bmclapi2.bangbang93.com/maven/a/b.jar", "https://libraries.minecraft.net/a/b.jar" }));
    Assert(downloader.Candidates("https://cdn.modrinth.com/a.jar").Count() == 1);
    return Task.CompletedTask;
});
Test("cancellation leaves an existing file untouched", async () =>
{
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    var path = PathFor("downloads/c.jar"); File.WriteAllText(path, "existing");
    using var downloader = new Downloader(new(), new Handler(_ => [1]));
    await Reject<OperationCanceledException>(() => downloader.FileAsync(new("https://fixture.invalid/a", path, new string('0', 40)), cancel.Token));
    Assert(File.ReadAllText(path) == "existing");
});
Test("game installation verifies client, libraries, index and hashed assets", async () =>
{
    byte[] client = Encoding.UTF8.GetBytes("minecraft-client"), library = [1, 3, 5], asset = [2, 4, 6];
    var assetHash = Sha(asset);
    var index = JsonSerializer.SerializeToUtf8Bytes(new { objects = new Dictionary<string, object> { ["minecraft/lang/en_us.json"] = new { hash = assetHash, size = asset.Length } } });
    var manifest = JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = "fixture-1", type = "release", mainClass = "net.minecraft.client.Main",
        downloads = new { client = new { url = "https://fixture.invalid/client", sha1 = Sha(client), size = client.Length } },
        libraries = new[] { new { name = "test:lib:1.0", downloads = new { artifact = new { url = "https://fixture.invalid/library", sha1 = Sha(library), size = library.Length, path = "test/lib/1.0/lib-1.0.jar" } } } },
        assetIndex = new { id = "fixture-index", url = "https://fixture.invalid/index", sha1 = Sha(index), size = index.Length },
        arguments = new { game = new[] { "--username", "${auth_player_name}" }, jvm = new[] { "-cp", "${classpath}" } }
    });
    var handler = new Handler(uri => uri.AbsolutePath switch { "/version" => manifest, "/client" => client, "/library" => library, "/index" => index, _ when uri.Host == "resources.download.minecraft.net" => asset, _ => throw new IOException("Unexpected request: " + uri) });
    var settings = new LauncherSettings { GameDirectory = PathFor("installed"), SourceIndex = 1 };
    using var downloader = new Downloader(settings, handler);
    var minecraft = new MinecraftService(settings, downloader);
    await minecraft.InstallAsync(new("fixture-1", "release", "https://fixture.invalid/version", Sha(manifest), ""), "原版");
    Assert(await Downloader.ValidAsync(PathFor("installed/versions/fixture-1/fixture-1.jar"), Sha(client)));
    Assert(await Downloader.ValidAsync(PathFor($"installed/assets/objects/{assetHash[..2]}/{assetHash}"), assetHash));
    var requests = handler.Count; await minecraft.RepairAsync("fixture-1"); Assert(handler.Count == requests);
    File.WriteAllText(PathFor("installed/libraries/test/lib/1.0/lib-1.0.jar"), "corrupt");
    await minecraft.RepairAsync("fixture-1"); Assert(handler.Count == requests + 1);
});
Test("version inheritance keeps native classifiers and detects cycles", async () =>
{
    var directory = PathFor("inheritance");
    Storage.Write(Path.Combine(directory, "versions/base/base.json"), JsonNode.Parse("""{"id":"base","mainClass":"Main","libraries":[{"name":"g:a:1"},{"name":"g:a:1:natives-windows"}],"arguments":{"jvm":["-cp","${classpath}"]}}"""));
    Storage.Write(Path.Combine(directory, "versions/child/child.json"), JsonNode.Parse("""{"id":"child","inheritsFrom":"base","libraries":[{"name":"g:a:2"}],"arguments":{"game":["--demo"]}}"""));
    var settings = new LauncherSettings { GameDirectory = directory }; using var downloader = new Downloader(settings);
    var minecraft = new MinecraftService(settings, downloader);
    var merged = minecraft.ReadVersion("child"); Assert(merged["libraries"]!.AsArray().Count == 2 && merged["arguments"]!["jvm"]!.AsArray().Count == 2);
    Storage.Write(Path.Combine(directory, "versions/base/base.json"), JsonNode.Parse("""{"id":"base","inheritsFrom":"child"}"""));
    await Reject<InvalidDataException>(() => Task.FromResult(minecraft.ReadVersion("child")));
});
Test("OS and feature rules exclude unsupported arguments", () =>
{
    Assert(!MinecraftService.Allowed(JsonNode.Parse("""[{"action":"allow","os":{"name":"linux"}}]""")));
    Assert(MinecraftService.Allowed(JsonNode.Parse("""[{"action":"allow","os":{"name":"windows"}}]""")));
    var args = JsonNode.Parse("""["literal",{"rules":[{"action":"allow","features":{"is_demo_user":true}}],"value":"--demo"},{"rules":[{"action":"allow","os":{"name":"windows"}}],"value":["a b","c"]}]""")!.AsArray();
    Assert(MinecraftService.Arguments(args).SequenceEqual(new[] { "literal", "a b", "c" }));
    return Task.CompletedTask;
});
Test("Rust instance metadata preserves MiB memory and extension fields", () =>
{
    var directory = PathFor("legacy");
    Storage.Write(Path.Combine(directory, "instances/test/nscl-instance.json"), JsonNode.Parse("""{"id":"test","name":"Legacy","version_id":"1.20.1","isolation":"isolated","memory":4096,"pinned":true,"future_field":{"value":3}}"""));
    var store = new InstanceStore(directory); var instance = store.List().Single();
    Assert(instance.Memory == 4096 && instance.Pinned && instance.VersionId == "1.20.1");
    store.Save(instance); var saved = JsonNode.Parse(File.ReadAllText(store.Metadata(instance)))!;
    Assert(saved["future_field"]!["value"]!.GetValue<int>() == 3);
    return Task.CompletedTask;
});
Test("backup excludes credentials and caches, restores and clones game content", async () =>
{
    var store = new InstanceStore(PathFor("backups"));
    var instance = new GameInstance { Id = "world", Name = "World", VersionId = "1.20.1" }; store.Save(instance);
    var directory = store.GameDirectory(instance); Directory.CreateDirectory(Path.Combine(directory, "saves", "world"));
    File.WriteAllText(Path.Combine(directory, "saves", "world", "level.dat"), "world-v1");
    File.WriteAllText(Path.Combine(directory, "accounts.json"), "secret");
    var archive = await store.BackupAsync(instance);
    using (var zip = ZipFile.OpenRead(archive)) Assert(zip.Entries.All(e => e.FullName != "accounts.json"));
    File.WriteAllText(Path.Combine(directory, "saves", "world", "level.dat"), "world-v2");
    await store.RestoreAsync(instance, archive);
    Assert(File.ReadAllText(Path.Combine(directory, "saves", "world", "level.dat")) == "world-v1");
    var clone = await store.CloneAsync(instance, "Copy");
    Assert(clone.Id != instance.Id && File.ReadAllText(Path.Combine(store.GameDirectory(clone), "saves", "world", "level.dat")) == "world-v1");
    Assert(File.ReadAllText(Path.Combine(directory, "accounts.json")) == "secret");
});
Test("archive validation rejects traversal and duplicate paths before writing", async () =>
{
    var archive = PathFor("bad.zip");
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) { zip.CreateEntry("valid.txt"); zip.CreateEntry("../escape.txt"); }
    var destination = PathFor("bad-extracted");
    await Reject<InvalidDataException>(() => InstanceStore.ExtractAsync(archive, destination)); Assert(!Directory.Exists(destination));
    var duplicate = PathFor("duplicate.zip");
    using (var zip = ZipFile.Open(duplicate, ZipArchiveMode.Create)) { zip.CreateEntry("a.txt"); zip.CreateEntry("A.txt"); }
    await Reject<InvalidDataException>(() => InstanceStore.ExtractAsync(duplicate, destination));
});
Test("recycled instances restore content, settings and metadata without overwriting conflicts", async () =>
{
    var store = new InstanceStore(PathFor("recycled"));
    var instance = new GameInstance { Id = "recycle-test", Name = "恢复测试", VersionId = "1.21.4", Memory = 6144, Launch = new LaunchOptions { Fullscreen = true } };
    store.Save(instance);
    var game = store.GameDirectory(instance);
    Directory.CreateDirectory(Path.Combine(game, "saves", "world"));
    File.WriteAllText(Path.Combine(game, "saves", "world", "level.dat"), "world-content");
    instance.Name = "更新名称";
    var trash = store.Archive(instance);
    Assert(!Directory.Exists(game) && store.List().Count == 0);
    var archived = store.Archived().Single();
    Assert(archived.Instance.Name == "更新名称" && archived.Instance.Memory == 6144);
    Directory.CreateDirectory(game); File.WriteAllText(Path.Combine(game, "keep.txt"), "keep");
    await Reject<IOException>(() => Task.FromResult(store.RestoreArchived(archived.Entry)));
    Assert(Directory.Exists(trash) && File.ReadAllText(Path.Combine(game, "keep.txt")) == "keep");
    File.Delete(Path.Combine(game, "keep.txt")); Directory.Delete(game);
    var restored = store.RestoreArchived(archived.Entry);
    Assert(restored.Launch?.Fullscreen == true && File.ReadAllText(Path.Combine(store.GameDirectory(restored), "saves", "world", "level.dat")) == "world-content");
    Assert(store.Archived().Count == 0 && store.List().Single().Id == instance.Id);
});
Test("recycle recovery rejects traversal and metadata redirecting outside the instance directory", async () =>
{
    var store = new InstanceStore(PathFor("invalid-recycled"));
    var instance = new GameInstance { Id = "invalid-recycle", Name = "Test", VersionId = "1.21.4" };
    store.Save(instance); var trash = store.Archive(instance);
    await Reject<InvalidDataException>(() => Task.FromResult(store.RestoreArchived("../escape")));
    instance.GamePath = PathFor("outside-instance");
    Storage.Write(Path.Combine(trash, "nscl-instance.json"), instance);
    await Reject<InvalidDataException>(() => Task.FromResult(store.RestoreArchived(Path.GetFileName(trash))));
    Assert(Directory.Exists(trash) && !Directory.Exists(instance.GamePath));
});
Test("Rust archived instances restore metadata while shared game content stays in place", async () =>
{
    var directory = PathFor("rust-recycled"); var store = new InstanceStore(directory);
    var archive = Path.Combine(directory, "archived-instances", "archive-rust-fixture");
    Storage.Write(Path.Combine(archive, "nscl-instance.json"), JsonNode.Parse("""{"id":"rust-shared","name":"Rust shared","version_id":"1.21.4","isolation":"shared","memory":6144,"future_field":{"kept":true}}"""));
    Directory.CreateDirectory(Path.Combine(directory, "saves")); File.WriteAllText(Path.Combine(directory, "saves", "world.dat"), "shared-world");
    var entry = store.Archived().Single(); Assert(entry.ArchiveRoot == "archived-instances");
    var restored = store.RestoreArchived(entry.Entry, entry.ArchiveRoot);
    Assert(store.GameDirectory(restored) == Path.GetFullPath(directory) && restored.Memory == 6144 && restored.AdditionalData!.ContainsKey("future_field"));
    Assert(File.ReadAllText(Path.Combine(directory, "saves", "world.dat")) == "shared-world" && !Directory.Exists(archive));
    await Reject<InvalidDataException>(() => Task.FromResult(store.RestoreArchived("anything", "../outside")));
});
Test("launch options preserve argument boundaries and reject identity overrides", async () =>
{
    new LaunchOptions { JvmArguments = ["-Dexample=value with spaces"] }.Validate();
    foreach (var arg in new[] { "--accessToken=secret", "--uuid", "--gameDir=x", "--USERNAME=Other" })
        await Reject<ArgumentException>(() => { new LaunchOptions { GameArguments = [arg] }.Validate(); return Task.CompletedTask; });
});
Test("offline identities never access the credential vault", async () =>
{
    using var service = new AccountService(new DenyVault());
    var identity = await service.IdentityAsync(new PlayerAccount { Id = Storage.OfflineUuid("Steve"), Name = "Steve", Kind = "offline" });
    Assert(identity.AccessToken == "0");
});
Test("external authorization validates client identity before storing tokens", async () =>
{
    var vault = new MemoryVault();
    var response = Encoding.UTF8.GetBytes("""{"accessToken":"private-token","clientToken":"wrong-client","selectedProfile":{"id":"0123456789abcdef0123456789abcdef","name":"Steve"}}""");
    using var service = new AccountService(vault, new Handler(_ => response));
    await Reject<InvalidDataException>(() => service.LoginExternalAsync("https://fixture.invalid/", "user", "password"));
    Assert(vault.Writes == 0);
});
Test("Microsoft browser callbacks enforce loopback, path, state and duplicate parameters", async () =>
{
    using var authorization = new MicrosoftBrowserAuthorization("http://127.0.0.1:29112/oauth/callback");
    var uri = authorization.AuthorizationUri("0c342b6c-38ee-414d-8f83-8df917817e2b");
    Assert(uri.Query.Contains("code_challenge_method=S256", StringComparison.Ordinal) && uri.Query.Contains("code_challenge=", StringComparison.Ordinal));
    await Reject<InvalidDataException>(() => Task.FromResult(authorization.ParseCallback(new Uri("http://127.0.0.1:29112/wrong?code=x&state=" + Uri.EscapeDataString(authorization.State)))));
    await Reject<InvalidDataException>(() => Task.FromResult(authorization.ParseCallback(new Uri("http://127.0.0.1:29112/oauth/callback?code=x&state=bad"))));
    await Reject<InvalidDataException>(() => Task.FromResult(authorization.ParseCallback(new Uri("http://127.0.0.1:29112/oauth/callback?code=x&code=y&state=" + Uri.EscapeDataString(authorization.State)))));
    var receive = authorization.ReceiveCodeAsync();
    using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync("127.0.0.1", 29112);
    await using var stream = client.GetStream();
    var target = "/oauth/callback?code=browser-code&state=" + Uri.EscapeDataString(authorization.State);
    var request = Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:29112\r\nConnection: close\r\n\r\n");
    await stream.WriteAsync(request); var code = await receive;
    Assert(code == "browser-code");
});
Test("Microsoft renewal detects identity changes and vault failures never leak tokens", async () =>
{
    var account = new PlayerAccount { Id = "0123456789abcdef0123456789abcdef", Name = "Selected", Kind = "microsoft", ClientId = "0c342b6c-38ee-414d-8f83-8df917817e2b" };
    var vault = new MemoryVault(); vault.Write(account.Id, new("refresh-secret"));
    using var mismatch = new AccountService(vault, new RequestHandler(request =>
    {
        var uri = request.RequestUri!;
        if (uri.Host == "login.microsoftonline.com") return JsonResponse("{\"access_token\":\"access-secret\",\"refresh_token\":\"refresh-secret-2\"}");
        if (uri.Host == "user.auth.xboxlive.com") return JsonResponse("{\"Token\":\"xbox\",\"DisplayClaims\":{\"xui\":[{\"uhs\":\"u\"}]}}");
        if (uri.Host == "xsts.auth.xboxlive.com") return JsonResponse("{\"Token\":\"xsts\",\"DisplayClaims\":{\"xui\":[{\"uhs\":\"u\",\"xid\":\"x\"}]}}");
        if (uri.AbsolutePath == "/launcher/login") return JsonResponse("{\"access_token\":\"minecraft\",\"expires_in\":3600}");
        if (uri.AbsolutePath == "/entitlements/license") return JsonResponse("{\"items\":[{\"name\":\"game_minecraft\"}]}");
        if (uri.AbsolutePath == "/minecraft/profile") return JsonResponse("{\"id\":\"fedcba9876543210fedcba9876543210\",\"name\":\"Other\"}");
        throw new Exception("Unexpected renewal endpoint " + uri);
    }));
    await Reject<InvalidOperationException>(() => mismatch.IdentityAsync(account));
    var failing = new AccountService(new FailingVault(), new RequestHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("secret-token") }));
    await Reject<InvalidOperationException>(async () => await failing.LoginMicrosoftDeviceAsync("0c342b6c-38ee-414d-8f83-8df917817e2b", _ => { }));
});
Test("workspace persists accounts and selected identities without access tokens", () =>
{
    var path = PathFor("workspace");
    using (var workspace = new LauncherWorkspace(path, new MemoryVault())) { workspace.Settings.GameDirectory = PathFor("workspace/game"); workspace.AddOffline("Steve"); }
    using var loaded = new LauncherWorkspace(path, new MemoryVault());
    Assert(loaded.Accounts.Single().Name == "Steve" && loaded.Settings.SelectedAccount == Storage.OfflineUuid("Steve"));
    Assert(!File.ReadAllText(Path.Combine(path, "accounts.json")).Contains("Token", StringComparison.Ordinal));
    return Task.CompletedTask;
});

Test("legacy relay replays frames until acknowledged and enforces role permissions", RelayProtocolTests.ReplayAsync);
Test("legacy relay bounds frame queues, connection counts and long polling", RelayProtocolTests.LimitsAsync);
Test("legacy relay wakes pollers and closes revoked members' rooms and streams", RelayProtocolTests.WakeAndRevokeAsync);
Test("frpc tickets match Rust HMAC payload and reject expiry or challenge changes", RelayProtocolTests.TicketsAsync);
Test("world metadata parser reads big-endian gzip NBT and reports corrupt worlds", () =>
{
    var game = PathFor("world-metadata"); var directory = Path.Combine(game, "saves", "world"); Directory.CreateDirectory(directory);
    using (var file = File.Create(Path.Combine(directory, "level.dat")))
    using (var gzip = new GZipStream(file, CompressionMode.Compress))
    {
        void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); gzip.WriteByte((byte)(bytes.Length >> 8)); gzip.WriteByte((byte)bytes.Length); gzip.Write(bytes); }
        void Tag(byte type, string name) { gzip.WriteByte(type); Text(name); }
        Tag(10, ""); Tag(10, "Data"); Tag(8, "LevelName"); Text("验证世界");
        Tag(3, "GameType"); gzip.Write([0, 0, 0, 1]);
        Tag(10, "Version"); Tag(8, "Name"); Text("1.21.4"); gzip.WriteByte(0);
        gzip.WriteByte(0); gzip.WriteByte(0);
    }
    var world = GameData.Worlds(game).Single(); Assert(world.Name == "验证世界" && world.Mode == "创造" && world.Version == "1.21.4" && world.Error is null);
    File.WriteAllText(Path.Combine(directory, "level.dat"), "bad-nbt"); Assert(GameData.Worlds(game).Single().Error is not null);
    return Task.CompletedTask;
});
Test("room environment comparison identifies version and mod mismatches", () =>
{
    var local = new GameEnvironment { Minecraft = "1.21.4", Loader = "fabric", LoaderVersion = "0.16.10", Mods = [new("sha1:a", "a")] };
    var remote = new GameEnvironment { Minecraft = "1.20.1", Loader = "forge", LoaderVersion = "47.0", Mods = [new("sha1:b", "b")] };
    Assert(local.Differences(remote).Count == 3 && local.Differences(local).Count == 0);
    return Task.CompletedTask;
});
Test("pack upgrades preserve personal files, snapshot old version and support rollback", async () =>
{
    using var workspace = new LauncherWorkspace(PathFor("pack-config"), new MemoryVault());
    workspace.Settings.GameDirectory = PathFor("pack-game");
    var old = new GameInstance { Id = "pack-upgrade", Name = "Pack", VersionId = "old", Group = "整合包" }; workspace.Instances.Save(old);
    var directory = workspace.Instances.GameDirectory(old); Directory.CreateDirectory(Path.Combine(directory, "mods"));
    File.WriteAllText(Path.Combine(directory, "mods", "old.jar"), "old-mod");
    Directory.CreateDirectory(Path.Combine(directory, "saves", "world")); File.WriteAllText(Path.Combine(directory, "saves", "world", "level.dat"), "personal-world");
    File.WriteAllText(Path.Combine(directory, "options.txt"), "personal-settings");
    File.WriteAllText(Path.Combine(directory, "mods", "personal.jar"), "personal-mod");
    string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    Storage.Write(Path.Combine(directory, ".nscl-pack.json"), new PackReceipt("Pack", "1.0", new() { ["mods/old.jar"] = Hash("old-mod") }));
    var prepared = new GameInstance { Id = "pack-next", Name = "Pack", VersionId = "new", Loader = "Fabric", GamePath = PathFor("pack-prepared") };
    var staging = workspace.Instances.GameDirectory(prepared); Directory.CreateDirectory(Path.Combine(staging, "mods"));
    File.WriteAllText(Path.Combine(staging, "mods", "new.jar"), "new-mod");
    Storage.Write(Path.Combine(staging, ".nscl-pack.json"), new PackReceipt("Pack", "2.0", new() { ["mods/new.jar"] = Hash("new-mod") }));
    var plan = new PackUpdatePlan(old, prepared, "1.0", "2.0", ["新增 mods/new.jar", "移除 mods/old.jar"], [], new() { ["mods/old.jar"] = Hash("old-mod"), ["mods/new.jar"] = null });
    await new PackUpdateService(workspace).ApplyAsync(plan, false);
    Assert(old.VersionId == "new" && !File.Exists(Path.Combine(directory, "mods", "old.jar")) && File.Exists(Path.Combine(directory, "mods", "new.jar")));
    Assert(File.ReadAllText(Path.Combine(directory, "saves", "world", "level.dat")) == "personal-world" && File.ReadAllText(Path.Combine(directory, "options.txt")) == "personal-settings" && File.Exists(Path.Combine(directory, "mods", "personal.jar")));
    var restore = workspace.Instances.Backups(old).Single(); await workspace.Instances.RestoreAsync(old, restore);
    Assert(old.VersionId == "old" && File.Exists(Path.Combine(directory, "mods", "old.jar")) && !File.Exists(Path.Combine(directory, "mods", "new.jar")));
});
Test("local mod recognition, version locks and safe import use real JAR metadata", async () =>
{
    using var workspace = new LauncherWorkspace(PathFor("local-mod-config"), new MemoryVault()); workspace.Settings.GameDirectory = PathFor("local-mod-game");
    var instance = new GameInstance { Id = "local-mod", Name = "Local", VersionId = "1.21.4", Loader = "Fabric" }; workspace.Instances.Save(instance);
    Storage.Write(Path.Combine(workspace.Settings.GameDirectory, "versions/1.21.4/1.21.4.json"), JsonNode.Parse("""{"id":"1.21.4","libraries":[]}"""));
    var source = PathFor("fixture-mod.jar");
    using (var zip = ZipFile.Open(source, ZipArchiveMode.Create)) { using var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()); writer.Write("""{"id":"fixture","name":"Fixture Mod","version":"2.0"}"""); }
    var local = new LocalContentService(workspace); await local.ImportAsync(instance, source);
    var mod = local.List(instance).Single(); Assert(mod.Name == "Fixture Mod" && mod.Version == "2.0" && mod.Enabled);
    local.SetLocked(instance, mod, true); Assert(local.List(instance).Single().Locked);
    await Reject<IOException>(() => local.ImportAsync(instance, source));
});
Test("pack export has a valid index and excludes credentials, logs and default saves", async () =>
{
    using var workspace = new LauncherWorkspace(PathFor("export-config"), new MemoryVault()); workspace.Settings.GameDirectory = PathFor("export-game");
    var instance = new GameInstance { Id = "export", Name = "Export", VersionId = "1.21.4" }; workspace.Instances.Save(instance);
    Storage.Write(Path.Combine(workspace.Settings.GameDirectory, "versions/1.21.4/1.21.4.json"), JsonNode.Parse("""{"id":"1.21.4","libraries":[]}"""));
    var directory = workspace.Instances.GameDirectory(instance);
    Directory.CreateDirectory(Path.Combine(directory, "mods")); File.WriteAllText(Path.Combine(directory, "mods", "mod.jar"), "mod");
    File.WriteAllText(Path.Combine(directory, "accounts.json"), "secret");
    Directory.CreateDirectory(Path.Combine(directory, "saves")); File.WriteAllText(Path.Combine(directory, "saves", "world"), "save");
    var path = await workspace.Content.ExportPackAsync(instance, PathFor("exported.mrpack"));
    using var archive = ZipFile.OpenRead(path);
    Assert(archive.GetEntry("modrinth.index.json") is not null && archive.GetEntry("overrides/mods/mod.jar") is not null);
    Assert(archive.Entries.All(e => !e.FullName.Contains("accounts") && !e.FullName.Contains("saves")));
});
Test("download retries resume from the received byte offset and validate the final digest", async () =>
{
    byte[] bytes = [10, 20, 30, 40, 50, 60]; var requests = 0; var sawRange = false;
    var handler = new RequestHandler(request =>
    {
        requests++;
        if (requests == 1) return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(bytes[..3])) };
        sawRange = request.Headers.Range?.Ranges.Single().From == 3;
        var content = new ByteArrayContent(bytes[3..]); content.Headers.ContentRange = new(3, 5, 6);
        return new(HttpStatusCode.PartialContent) { Content = content };
    });
    using var downloader = new Downloader(new() { SourceIndex = 1 }, handler);
    var path = PathFor("resume/output.jar");
    await downloader.FileAsync(new("https://fixture.invalid/resume", path, Sha(bytes), bytes.Length));
    Assert(sawRange && requests == 2 && File.ReadAllBytes(path).SequenceEqual(bytes));
});
Test("download pause holds requests until resumed and still supports cancellation", async () =>
{
    var handler = new Handler(_ => [1, 2, 3]); using var downloader = new Downloader(new() { SourceIndex = 1 }, handler);
    downloader.Pause(); var task = downloader.FileAsync(new("https://fixture.invalid/paused", PathFor("pause/a"), Sha([1, 2, 3]), 3));
    await Task.Delay(80); Assert(handler.Count == 0 && !task.IsCompleted);
    downloader.Resume(); await task; Assert(handler.Count == 1);
    downloader.Pause(); using var cancel = new CancellationTokenSource(80);
    await Reject<OperationCanceledException>(() => downloader.FileAsync(new("https://fixture.invalid/cancel", PathFor("pause/b"), Sha([1])), cancel.Token));
});
Test("Microsoft device login verifies Java entitlement and keeps refresh tokens only in vault", async () =>
{
    var vault = new MemoryVault(); var shown = false;
    var handler = new RequestHandler(request =>
    {
        var uri = request.RequestUri!;
        var body = uri.Host switch
        {
            "login.microsoftonline.com" when uri.AbsolutePath.EndsWith("/devicecode") => """{"device_code":"private-device-code","user_code":"ABCD-EFGH","verification_uri":"https://www.microsoft.com/link","expires_in":120,"interval":1}""",
            "login.microsoftonline.com" => """{"access_token":"private-ms-token","refresh_token":"private-refresh-token"}""",
            "user.auth.xboxlive.com" => """{"Token":"private-xbox-token","DisplayClaims":{"xui":[{"uhs":"12345"}]}}""",
            "xsts.auth.xboxlive.com" => """{"Token":"private-xsts-token","DisplayClaims":{"xui":[{"uhs":"12345","xid":"67890"}]}}""",
            "api.minecraftservices.com" when uri.AbsolutePath == "/launcher/login" => """{"access_token":"private-minecraft-token","expires_in":3600}""",
            "api.minecraftservices.com" when uri.AbsolutePath == "/entitlements/license" => """{"items":[{"name":"game_minecraft"}]}""",
            "api.minecraftservices.com" when uri.AbsolutePath == "/minecraft/profile" => """{"id":"0123456789abcdef0123456789abcdef","name":"VerifyPlayer"}""",
            _ => throw new Exception("Unexpected auth endpoint " + uri)
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    });
    using var authentication = new AccountService(vault, handler);
    var session = await authentication.LoginMicrosoftDeviceAsync("0c342b6c-38ee-414d-8f83-8df917817e2b", code => shown = code.Code == "ABCD-EFGH");
    Assert(shown && session.Account.Kind == "microsoft" && session.Token == "private-minecraft-token" && vault.Writes == 1);
    Assert(vault.Read(session.Account.Id).RefreshToken == "private-refresh-token");
    var serialized = JsonSerializer.Serialize(session.Account); Assert(!serialized.Contains("private-"));
    var identity = await authentication.IdentityAsync(session.Account); Assert(identity.UserType == "msa" && identity.Xuid == "67890");
    using var sessionOnly = new AccountService(new FailingVault(), handler);
    var transient = await sessionOnly.LoginMicrosoftDeviceAsync("0c342b6c-38ee-414d-8f83-8df917817e2b", _ => { });
    Assert(!transient.IsPersistent);
});
Test("semantic versions compare numeric prereleases and stable releases", () =>
{
    Assert(SemanticVersion.Parse("1.0.0-beta.10").CompareTo(SemanticVersion.Parse("1.0.0-beta.2")) > 0);
    Assert(SemanticVersion.Parse("1.0.0").CompareTo(SemanticVersion.Parse("1.0.0-rc.1")) > 0);
    Assert(SemanticVersion.Parse("v1.2.3+build").CompareTo(SemanticVersion.Parse("1.2.3")) == 0);
    Assert(!SemanticVersion.TryParse("1.0.0-beta.01", out _)); return Task.CompletedTask;
});
Test("skin normalization supports legacy skins and rendering rotates textured geometry", async () =>
{
    var data = new byte[64 * 32 * 4];
    for (var i = 0; i < data.Length; i += 4) { data[i] = 70; data[i + 1] = 110; data[i + 2] = (byte)(i % 255); data[i + 3] = 255; }
    var skin = SkinRenderer.Normalize(data, 64, 32);
    Assert(skin.Bgra.Length == 64 * 64 * 4);
    var front = SkinRenderer.Render(skin, -.35f, .1f, 160, 190);
    var side = SkinRenderer.Render(skin, 1f, .1f, 160, 190);
    Assert(front.Where((_, i) => i % 4 == 3).Count(a => a == 255) > 1000);
    Assert(!front.SequenceEqual(side));
    await Reject<InvalidDataException>(() => Task.FromResult(SkinRenderer.Normalize(data, 64, 32, true)));
});
Test("offline local skin previews are persisted with model metadata and removable", async () =>
{
    var source = PathFor("skin.png"); File.Copy(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "assets", "steve.png"), source, true);
    var account = new PlayerAccount { Id = Storage.OfflineUuid("Steve"), Name = "Steve", Kind = "offline" };
    using var authentication = new AccountService(new DenyVault());
    using var skins = new SkinService(authentication, PathFor("skin-data"));
    var saved = await skins.SaveLocalAsync(account, source, true);
    Assert(saved.Slim && File.Exists(saved.Path));
    Assert((await skins.GetAsync(account))?.Slim == true);
    var original = File.ReadAllBytes(saved.Path);
    var invalid = PathFor("invalid-skin.png"); File.WriteAllBytes(invalid, [137, 80, 78, 71, 13, 10, 26, 10]);
    await Reject<InvalidDataException>(() => skins.SaveLocalAsync(account, invalid, false));
    Assert(File.ReadAllBytes(saved.Path).SequenceEqual(original) && (await skins.GetAsync(account))?.Slim == true);
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Reject<OperationCanceledException>(() => skins.SaveLocalAsync(account, source, false, cancel.Token));
    Assert(File.ReadAllBytes(saved.Path).SequenceEqual(original));
    skins.RemoveLocal(account); Assert(!File.Exists(saved.Path));
    await Reject<InvalidOperationException>(() => skins.SaveLocalAsync(new PlayerAccount { Id = account.Id, Kind = "microsoft" }, source, false));
});
Test("legacy import converts memory and retains isolated game paths", () =>
{
    var legacy = PathFor("old-config"); Directory.CreateDirectory(legacy);
    Storage.Write(Path.Combine(legacy, "nscl-settings.json"), JsonNode.Parse(JsonSerializer.Serialize(new { game_directory = PathFor("old-game"), memory = 6144, auto_java = true, auto_memory = false, source = new { kind = "Official", parallel_downloads = 4 } })));
    Storage.Write(Path.Combine(legacy, "nscl-accounts.json"), JsonNode.Parse(JsonSerializer.Serialize(new { accounts = new[] { new { id = Storage.OfflineUuid("Steve"), name = "Steve", kind = "offline" } }, selected = Storage.OfflineUuid("Steve") })));
    using var workspace = new LauncherWorkspace(PathFor("imported-config"), new MemoryVault());
    LegacyImport.Import(workspace, legacy);
    Assert(workspace.Settings.MemoryGiB == 6 && workspace.Settings.SourceIndex == 1 && workspace.Accounts.Single().Name == "Steve");
    return Task.CompletedTask;
});
Test("launch starts Java with exact argument boundaries and redacts session tokens", async () =>
{
    var runtimes = await MinecraftService.DiscoverJavaAsync();
    var runtime = runtimes.FirstOrDefault(r => r.Major == 17 && File.Exists(Path.Combine(Path.GetDirectoryName(r.Path)!, "javac.exe"))) ?? throw new Exception("Install Java 17 JDK to run the launch integration regression.");
    var directory = PathFor("java-launch"); Directory.CreateDirectory(directory);
    var source = Path.Combine(directory, "FixtureMain.java");
    File.WriteAllText(source, """
    import java.nio.file.*;
    public class FixtureMain {
        public static void main(String[] args) throws Exception {
            Files.writeString(Path.of("fixture-result.txt"), String.join("|", args) + "\n" + System.getProperty("fixture"));
            for (String arg : args) System.out.println(arg);
        }
    }
    """);
    var compile = new System.Diagnostics.ProcessStartInfo(Path.Combine(Path.GetDirectoryName(runtime.Path)!, "javac.exe")) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    compile.ArgumentList.Add(source); await MinecraftService.RunProcessAsync(compile, null, default);
    var jar = Path.Combine(directory, "versions", "fixture-java", "fixture-java.jar"); Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
    using (var zip = ZipFile.Open(jar, ZipArchiveMode.Create)) zip.CreateEntryFromFile(Path.Combine(directory, "FixtureMain.class"), "FixtureMain.class");
    var jarBytes = File.ReadAllBytes(jar);
    Storage.Write(Path.Combine(directory, "versions", "fixture-java", "fixture-java.json"), JsonNode.Parse(JsonSerializer.Serialize(new { id = "fixture-java", type = "release", mainClass = "FixtureMain", javaVersion = new { majorVersion = 17 }, downloads = new { client = new { url = "https://fixture.invalid/client", sha1 = Sha(jarBytes), size = jarBytes.Length } }, libraries = Array.Empty<object>(), arguments = new { jvm = new[] { "-cp", "${classpath}" }, game = new[] { "--username", "${auth_player_name}", "--accessToken", "${auth_access_token}", "--gameDir", "${game_directory}" } } })));
    var settings = new LauncherSettings { GameDirectory = directory, JavaPath = runtime.Path, AutoJava = false, AutoMemory = false, MemoryGiB = 1, Launch = new LaunchOptions { JvmArguments = ["-Dfixture=value with spaces"], CustomResolution = true, Width = 1440, Height = 900, Fullscreen = true } };
    using var downloader = new Downloader(settings, new Handler(_ => throw new Exception("Launch must not download already verified fixtures")));
    var minecraft = new MinecraftService(settings, downloader);
    var instance = new GameInstance { Id = "java-world", Name = "Java world", VersionId = "fixture-java" };
    var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var process = await minecraft.LaunchAsync(instance, new("VerifyPlayer", Storage.OfflineUuid("VerifyPlayer"), "test-only-session-token"), logs.Enqueue);
    await process.WaitForExitAsync(); process.WaitForExit();
    Assert(process.ExitCode == 0);
    var result = File.ReadAllText(Path.Combine(new InstanceStore(directory).GameDirectory(instance), "fixture-result.txt"));
    Assert(result.Contains("--username|VerifyPlayer") && result.EndsWith("value with spaces"));
    Assert(result.Contains("--width|1440|--height|900|--fullscreen"));
    Assert(logs.All(line => !line.Contains("test-only-session-token")) && logs.Any(line => line.Contains("[redacted]")));
});

AppearanceTests.Register(Test, root);
GameDirectoryTests.Register(Test, root);
MigrationPreferencesTests.Register(Test, root);
WorldBackupTests.Register(Test, root);
AppearancePreferenceTests.Register(Test, root);
ManagedContentTests.Register(Test, root);
ShortcutTests.Register(Test, root);
InstanceDeletionTests.Register(Test, root);
HealthTests.Register(Test, root);
InstanceMigrationTests.Register(Test, root);
ExtraRootBackupTests.Register(Test, root);
DisabledContentTests.Register(Test, root);
LocalResourceTests.Register(Test, root);
var failed = 0;
foreach (var (name, action) in tests)
{
    try { await action(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.Error.WriteLine("FAIL " + name + "\n" + error); }
}
Console.WriteLine($"{tests.Count - failed} passed; {failed} failed. Fixtures: {root}");
return failed == 0 ? 0 : 1;

sealed class Handler(Func<Uri, byte[]> respond) : HttpMessageHandler
{
    public int Count;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); Interlocked.Increment(ref Count);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(respond(request.RequestUri!)) });
    }
}
sealed class DenyVault : ICredentialVault
{
    public void Write(string id, AccountCredential credential) => throw new Exception("Unexpected vault write");
    public AccountCredential Read(string id) => throw new Exception("Unexpected vault read");
    public void Remove(string id) => throw new Exception("Unexpected vault remove");
}
sealed class MemoryVault : ICredentialVault
{
    private readonly Dictionary<string, AccountCredential> values = [];
    public int Writes;
    public void Write(string id, AccountCredential credential) { values[id] = credential; Writes++; }
    public AccountCredential Read(string id) => values[id];
    public void Remove(string id) => values.Remove(id);
}
sealed class FailingVault : ICredentialVault
{
    public void Write(string id, AccountCredential credential) => throw new IOException("credential vault unavailable");
    public AccountCredential Read(string id) => throw new IOException("credential vault unavailable");
    public void Remove(string id) => throw new IOException("credential vault unavailable");
}
sealed class RequestHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(respond(request)); }
}
sealed class InterruptedStream(byte[] prefix) : Stream
{
    private bool read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (read) throw new IOException("Fixture interrupted transfer"); read = true; prefix.CopyTo(buffer, offset); return prefix.Length;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (read) throw new IOException("Fixture interrupted transfer"); read = true; prefix.CopyTo(buffer); return ValueTask.FromResult(prefix.Length);
    }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

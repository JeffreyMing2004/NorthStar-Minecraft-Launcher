using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed record GameVersion(string Id, string Type, string Url, string Sha1, string ReleaseTime);
public sealed record JavaRuntime(string Path, int Major);
public sealed record LaunchIdentity(string Name, string Id, string AccessToken = "0", string UserType = "legacy", string Xuid = "", string ClientId = "");

public sealed class MinecraftService(LauncherSettings settings, Downloader downloader)
{
    public const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private string Root => Path.GetFullPath(settings.GameDirectory);
    public async Task<IReadOnlyList<GameVersion>> VersionsAsync(CancellationToken ct = default)
    {
        var path = Storage.Child(Root, ".nscl/cache/version-manifest.json");
        JsonObject manifest;
        try
        {
            manifest = await downloader.JsonAsync(ManifestUrl, ct);
            if (manifest["versions"] is not JsonArray) throw new InvalidDataException("版本清单无效。");
            Storage.Write(path, manifest);
        }
        catch (IOException) when (File.Exists(path)) { manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!.AsObject(); }
        return manifest["versions"]!.AsArray().Select(v => new GameVersion(v!["id"]!.GetValue<string>(), v["type"]!.GetValue<string>(), v["url"]!.GetValue<string>(), v["sha1"]!.GetValue<string>(), v["releaseTime"]?.GetValue<string>() ?? "")).ToArray();
    }
    private string VersionPath(string id) => Storage.Child(Root, $"versions/{Storage.Id(id)}/{id}.json");
    public async Task<string> InstallAsync(GameVersion version, string loader, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var path = VersionPath(version.Id);
        progress?.Report(new("下载版本元数据"));
        await downloader.FileAsync(new(version.Url, path, version.Sha1), ct);
        await RepairAsync(version.Id, progress, ct);
        return loader != "原版" ? await InstallLoaderAsync(version.Id, loader, null, progress, ct) : version.Id;
    }
    public JsonObject ReadVersion(string id) => ReadVersion(id, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    private JsonObject ReadVersion(string id, HashSet<string> visiting)
    {
        if (visiting.Count > 16 || !visiting.Add(id)) throw new InvalidDataException("版本继承存在循环或层数过多。");
        var child = JsonNode.Parse(File.ReadAllText(VersionPath(id)))?.AsObject() ?? throw new InvalidDataException("版本配置为空。");
        if (child["inheritsFrom"] is not JsonValue parentId) return child;
        var parent = ReadVersion(parentId.GetValue<string>(), visiting);
        if (parent["jar"] is null) parent["jar"] = parent["id"]?.DeepClone();
        foreach (var (key, value) in child)
        {
            if (key == "libraries")
            {
                var libraries = value!.AsArray().Select(n => n!.DeepClone()).ToList();
                var names = libraries.Select(n => LibraryKey(n["name"]!.GetValue<string>())).ToHashSet();
                libraries.AddRange((parent["libraries"]?.AsArray() ?? []).Where(n => !names.Contains(LibraryKey(n!["name"]!.GetValue<string>()))).Select(n => n!.DeepClone()));
                parent[key] = new JsonArray(libraries.ToArray());
            }
            else if (key == "arguments")
            {
                var arguments = parent[key]?.DeepClone().AsObject() ?? new JsonObject();
                foreach (var (kind, entries) in value!.AsObject())
                {
                    var combined = arguments[kind]?.DeepClone().AsArray() ?? [];
                    foreach (var entry in entries!.AsArray()) combined.Add(entry!.DeepClone());
                    arguments[kind] = combined;
                }
                parent[key] = arguments;
            }
            else parent[key] = value?.DeepClone();
        }
        return parent;
    }
    private static string LibraryKey(string name)
    {
        var parts = name.Split('@');
        var coordinates = parts[0].Split(':');
        return string.Join(':', coordinates.Take(2)) + ":" + (coordinates.Length > 3 ? coordinates[3] : "") + "@" + (parts.Length > 1 ? parts[1] : "jar");
    }
    public static bool Allowed(JsonNode? rules)
    {
        if (rules is not JsonArray { Count: > 0 } list) return true;
        var allowed = false;
        foreach (var rule in list)
        {
            var os = rule?["os"];
            if (os?["name"]?.GetValue<string>() is string name && name != "windows") continue;
            if (os?["arch"]?.GetValue<string>() is string arch && arch is not ("x86_64" or "amd64")) continue;
            if (os?["version"]?.GetValue<string>() is string pattern && !Regex.IsMatch(Environment.OSVersion.Version.ToString(), pattern, RegexOptions.None, TimeSpan.FromSeconds(1))) continue;
            if (rule?["features"]?.AsObject().Any(p => p.Value?.GetValue<bool>() == true) == true) continue;
            allowed = rule?["action"]?.GetValue<string>() == "allow";
        }
        return allowed;
    }
    private static string MavenPath(string name)
    {
        var parts = name.Split('@');
        var coordinates = parts[0].Split(':');
        if (coordinates.Length is < 3 or > 4) throw new InvalidDataException("无效的 Maven 坐标。");
        var classifier = coordinates.Length == 4 ? "-" + coordinates[3] : "";
        return $"{coordinates[0].Replace('.', '/')}/{coordinates[1]}/{coordinates[2]}/{coordinates[1]}-{coordinates[2]}{classifier}.{(parts.Length > 1 ? parts[1] : "jar")}";
    }
    private IEnumerable<(DownloadFile File, bool Native)> Libraries(JsonObject version)
    {
        foreach (var library in version["libraries"]?.AsArray() ?? [])
        {
            if (library is null || !Allowed(library["rules"])) continue;
            var artifact = library["downloads"]?["artifact"];
            var name = library["name"]!.GetValue<string>();
            if (artifact is not null)
            {
                var path = artifact["path"]?.GetValue<string>() ?? MavenPath(name);
                var target = Storage.Child(Root, "libraries/" + path);
                if (artifact["url"]?.GetValue<string>() is not { Length: > 0 })
                {
                    yield return (new("", target, artifact["sha1"]?.GetValue<string>(), artifact["size"]?.GetValue<long>()), false);
                }
                else yield return (Artifact(artifact, target), false);
            }
            else if (library["natives"] is null)
            {
                var path = MavenPath(name);
                var url = (library["url"]?.GetValue<string>() ?? "https://libraries.minecraft.net/").TrimEnd('/') + "/" + path;
                yield return (new(url, Storage.Child(Root, "libraries/" + path)), false);
            }
            if (library["natives"]?["windows"]?.GetValue<string>() is string classifier)
            {
                classifier = classifier.Replace("${arch}", "64");
                var native = library["downloads"]?["classifiers"]?[classifier] ?? throw new InvalidDataException("缺少 Windows 原生库。");
                var path = native["path"]!.GetValue<string>();
                yield return (Artifact(native, Storage.Child(Root, "libraries/" + path)), true);
            }
        }
    }
    private static DownloadFile Artifact(JsonNode node, string path) => new(node["url"]!.GetValue<string>(), path, node["sha1"]?.GetValue<string>(), node["size"]?.GetValue<long>());
    public async Task RepairAsync(string id, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var version = ReadVersion(id);
        await NormalizeLibrariesAsync(version, ct);
        var clientId = version["jar"]?.GetValue<string>() ?? version["inheritsFrom"]?.GetValue<string>() ?? id;
        var files = Libraries(version).Select(l => l.File).ToList();
        if (version["downloads"]?["client"] is JsonNode client)
            files.Add(Artifact(client, Storage.Child(Root, $"versions/{Storage.Id(clientId)}/{clientId}.jar")));
        else if (!File.Exists(Storage.Child(Root, $"versions/{Storage.Id(clientId)}/{clientId}.jar"))) throw new InvalidDataException("缺少客户端 JAR 下载信息。");
        if (version["assetIndex"] is JsonNode index)
        {
            var indexId = Storage.Id(index["id"]!.GetValue<string>());
            var indexPath = Storage.Child(Root, $"assets/indexes/{indexId}.json");
            await downloader.FileAsync(Artifact(index, indexPath), ct);
            var assets = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct))!["objects"]!.AsObject();
            foreach (var (_, asset) in assets)
            {
                var hash = asset!["hash"]!.GetValue<string>();
                if (!Regex.IsMatch(hash, "^[0-9a-f]{40}$")) throw new InvalidDataException("资源哈希格式错误。");
                files.Add(new($"https://resources.download.minecraft.net/{hash[..2]}/{hash}", Storage.Child(Root, $"assets/objects/{hash[..2]}/{hash}"), hash, asset["size"]!.GetValue<long>()));
            }
        }
        if (version["logging"]?["client"]?["file"] is JsonNode log)
            files.Add(Artifact(log, Storage.Child(Root, "assets/log_configs/" + Storage.Id(log["id"]!.GetValue<string>()))));
        await downloader.FilesAsync(files, progress, ct);
        PrepareLegacyAssets(version, null, ct);
        await ExtractNativesAsync(id, version, ct);
        progress?.Report(new("安装完成", 1, 1));
    }
    private async Task NormalizeLibrariesAsync(JsonObject version, CancellationToken ct)
    {
        foreach (var library in version["libraries"]?.AsArray() ?? [])
        {
            if (library is null || !Allowed(library["rules"]) || library["downloads"]?["artifact"] is not null || library["natives"] is not null) continue;
            var path = MavenPath(library["name"]!.GetValue<string>());
            var url = (library["url"]?.GetValue<string>() ?? "https://libraries.minecraft.net/").TrimEnd('/') + "/" + path;
            var hash = library["sha1"]?.GetValue<string>() ?? (await downloader.TextAsync(url + ".sha1", ct)).Trim().Split(' ')[0];
            if (!Regex.IsMatch(hash, "^[a-fA-F0-9]{40}$")) throw new InvalidDataException("加载器库校验信息无效。");
            library["downloads"] = new JsonObject { ["artifact"] = new JsonObject { ["path"] = path, ["url"] = url, ["sha1"] = hash } };
        }
    }
    private async Task ExtractNativesAsync(string id, JsonObject version, CancellationToken ct)
    {
        var root = Storage.Child(Root, $"versions/{Storage.Id(id)}/natives");
        Directory.CreateDirectory(root);
        foreach (var (file, native) in Libraries(version))
        {
            if (!native) continue;
            using var zip = ZipFile.OpenRead(file.Path);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
                if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || entry.Length > 256 * 1024 * 1024) throw new InvalidDataException("原生库包含链接或超大文件。");
                var path = Storage.Child(root, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var input = entry.Open();
                await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
                await input.CopyToAsync(output, ct);
            }
        }
    }
    public async Task<string> InstallLoaderAsync(string minecraft, string loader, string? loaderVersion, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        if (loader is "Fabric" or "Quilt")
        {
            var host = loader == "Fabric" ? "https://meta.fabricmc.net/v2" : "https://meta.quiltmc.org/v3";
            if (loaderVersion is null)
            {
                var list = JsonNode.Parse(await downloader.TextAsync($"{host}/versions/loader/{Uri.EscapeDataString(minecraft)}", ct))!.AsArray();
                loaderVersion = list.FirstOrDefault()?["loader"]?["version"]?.GetValue<string>() ?? throw new InvalidOperationException("该游戏版本没有可用加载器。");
            }
            var fabricProfile = await downloader.JsonAsync($"{host}/versions/loader/{Uri.EscapeDataString(minecraft)}/{Uri.EscapeDataString(loaderVersion)}/profile/json", ct);
            var id = Storage.Id(fabricProfile["id"]!.GetValue<string>());
            await NormalizeLibrariesAsync(fabricProfile, ct);
            Storage.Write(VersionPath(id), fabricProfile);
            await RepairAsync(id, progress, ct);
            return id;
        }
        if (loader is not ("Forge" or "NeoForge")) throw new ArgumentException("未知加载器。");
        var repository = loader == "Forge" ? "https://maven.minecraftforge.net" : "https://maven.neoforged.net/releases";
        var legacyNeoForge = loader == "NeoForge" && minecraft == "1.20.1";
        var artifact = loader == "Forge" ? "net/minecraftforge/forge" : legacyNeoForge ? "net/neoforged/forge" : "net/neoforged/neoforge";
        if (loaderVersion is null)
        {
            loaderVersion = (await LoaderVersionsAsync(minecraft, loader, ct)).FirstOrDefault() ?? throw new InvalidOperationException("该 Minecraft 版本没有可用加载器。");
        }
        if ((loader == "Forge" || legacyNeoForge) && !loaderVersion.StartsWith(minecraft + "-", StringComparison.Ordinal)) loaderVersion = minecraft + "-" + loaderVersion;
        Storage.Id(loaderVersion);
        var name = loader == "Forge" || legacyNeoForge ? "forge" : "neoforge";
        var url = $"{repository}/{artifact}/{loaderVersion}/{name}-{loaderVersion}-installer.jar";
        var checksum = (await downloader.TextAsync(url + ".sha1", ct)).Trim().Split(' ')[0];
        if (!Regex.IsMatch(checksum, "^[a-fA-F0-9]{40}$")) throw new InvalidDataException("加载器校验清单无效。");
        var installer = Storage.Child(Root, $".nscl/installers/{name}-{loaderVersion}.jar");
        await downloader.FileAsync(new(url, installer, checksum), ct);
        using var zip = ZipFile.OpenRead(installer);
        using var profileStream = zip.GetEntry("install_profile.json")?.Open() ?? throw new InvalidDataException("加载器缺少安装配置。");
        var profile = (await JsonNode.ParseAsync(profileStream, cancellationToken: ct))!.AsObject();
        if ((profile["minecraft"] ?? profile["install"]?["minecraft"])?.GetValue<string>() != minecraft) throw new InvalidDataException("加载器与 Minecraft 版本不一致。");
        JsonObject child;
        if (profile["versionInfo"] is JsonObject legacy) child = legacy;
        else
        {
            var entry = profile["json"]?.GetValue<string>().TrimStart('/') ?? "version.json";
            using var childStream = zip.GetEntry(entry)?.Open() ?? throw new InvalidDataException("加载器启动配置缺失。");
            child = (await JsonNode.ParseAsync(childStream, cancellationToken: ct))!.AsObject();
        }
        var childId = Storage.Id(child["id"]!.GetValue<string>());
        if (child["inheritsFrom"]?.GetValue<string>() != minecraft) throw new InvalidDataException("加载器父版本不匹配。");
        var runtime = (await DiscoverJavaAsync(ct)).OrderByDescending(j => j.Major).FirstOrDefault() ?? await InstallJavaAsync(21, progress, ct);
        var launcherProfile = Path.Combine(Root, "launcher_profiles.json");
        if (!File.Exists(launcherProfile)) Storage.Write(launcherProfile, new { profiles = new { } });
        progress?.Report(new("运行已校验的官方加载器安装器"));
        var start = new ProcessStartInfo(runtime.Path) { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var installerTemp = Storage.Child(Root, ".nscl/installers/temp/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(installerTemp);
        start.ArgumentList.Add("-Djava.io.tmpdir=" + installerTemp);
        start.Environment["TEMP"] = installerTemp; start.Environment["TMP"] = installerTemp;
        foreach (var arg in new[] { "-jar", installer, "--installClient", Root }) start.ArgumentList.Add(arg);
        await RunProcessAsync(start, progress, ct);
        if (!File.Exists(VersionPath(childId))) throw new InvalidDataException("安装器没有生成预期的游戏版本。");
        await RepairAsync(childId, progress, ct);
        return childId;
    }
    public async Task<IReadOnlyList<string>> LoaderVersionsAsync(string minecraft, string loader, CancellationToken ct = default)
    {
        Storage.Id(minecraft);
        if (loader is "Fabric" or "Quilt")
        {
            var host = loader == "Fabric" ? "https://meta.fabricmc.net/v2" : "https://meta.quiltmc.org/v3";
            return JsonNode.Parse(await downloader.TextAsync($"{host}/versions/loader/{Uri.EscapeDataString(minecraft)}", ct))!.AsArray().Select(v => v!["loader"]!["version"]!.GetValue<string>()).Distinct().ToArray();
        }
        if (loader is not ("Forge" or "NeoForge")) return [];
        var repository = loader == "Forge" ? "https://maven.minecraftforge.net" : "https://maven.neoforged.net/releases";
        var legacy = loader == "NeoForge" && minecraft == "1.20.1";
        var artifact = loader == "Forge" ? "net/minecraftforge/forge" : legacy ? "net/neoforged/forge" : "net/neoforged/neoforge";
        var xml = System.Xml.Linq.XDocument.Parse(await downloader.TextAsync($"{repository}/{artifact}/maven-metadata.xml", ct));
        var prefix = loader == "Forge" || legacy ? minecraft + "-" : string.Join('.', minecraft.Split('.').Skip(1)) + ".";
        return xml.Descendants("version").Select(n => n.Value).Where(v => v.StartsWith(prefix, StringComparison.Ordinal)).OrderByDescending(v => string.Join('.', System.Text.RegularExpressions.Regex.Matches(v, "[0-9]+").Select(m => m.Value.PadLeft(12, '0'))), StringComparer.Ordinal).ToArray();
    }
    public static async Task RunProcessAsync(ProcessStartInfo start, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        using var process = new Process { StartInfo = start };
        process.Start();
        async Task DrainAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(ct) is string line) progress?.Report(new(line.Length > 300 ? line[..300] : line));
        }
        var output = DrainAsync(process.StandardOutput);
        var errors = DrainAsync(process.StandardError);
        try { await process.WaitForExitAsync(ct); await Task.WhenAll(output, errors); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        if (process.ExitCode != 0) throw new InvalidOperationException($"安装器退出码为 {process.ExitCode}。");
    }
    public async Task<JavaRuntime> InstallJavaAsync(int major, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        if (major is not (8 or 16 or 17 or 21 or 25)) throw new ArgumentException("不支持的 Java 主版本。");
        var metadata = JsonNode.Parse(await downloader.TextAsync($"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse", ct))!.AsArray();
        var package = metadata.FirstOrDefault()?["binary"]?["package"] ?? throw new InvalidOperationException("没有可用的 Windows Java 运行时。");
        var url = Downloader.WebUri(package["link"]!.GetValue<string>());
        if (url.Host != "github.com" || !url.AbsolutePath.StartsWith("/adoptium/")) throw new InvalidDataException("Java 下载来源无效。");
        var hash = package["checksum"]!.GetValue<string>();
        if (!Regex.IsMatch(hash, "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("Java 校验信息无效。");
        var baseDirectory = Path.Combine(Storage.DefaultDataDirectory, "runtimes");
        var archive = Path.Combine(baseDirectory, "downloads", hash + ".zip");
        progress?.Report(new($"下载 Java {major}"));
        await downloader.FileAsync(new(url.AbsoluteUri, archive, hash, package["size"]!.GetValue<long>(), "SHA256"), ct);
        var directory = Path.Combine(baseDirectory, "java-" + major + "-" + hash[..12]);
        if (!Directory.Exists(directory)) await InstanceStore.ExtractAsync(archive, directory, ct);
        var executable = Directory.EnumerateFiles(directory, "java.exe", SearchOption.AllDirectories).FirstOrDefault(p => Path.GetFileName(Path.GetDirectoryName(p)) == "bin") ?? throw new InvalidDataException("Java 包缺少可执行文件。");
        var runtime = await ProbeJavaAsync(executable, ct) ?? throw new InvalidDataException("Java 运行时无法启动。");
        if (runtime.Major != major) throw new InvalidDataException("Java 运行时版本不匹配。");
        return runtime;
    }
    public static async Task<JavaRuntime?> ProbeJavaAsync(string path, CancellationToken ct = default)
    {
        if (Path.GetFileName(path).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)) path = Path.Combine(Path.GetDirectoryName(path)!, "java.exe");
        try
        {
            var info = new ProcessStartInfo(path) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("-version");
            using var process = Process.Start(info)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { if (!process.HasExited) process.Kill(true); throw; }
            var text = await stderr + await stdout;
            var match = Regex.Match(text, "version \\\"(?<v>[0-9]+)(?:\\.(?<minor>[0-9]+))?");
            if (!match.Success) match = Regex.Match(text, "(?<v>[0-9]+)(?:\\.(?<minor>[0-9]+))?");
            var major = int.Parse(match.Groups["v"].Value);
            if (major == 1) major = int.Parse(match.Groups["minor"].Value);
            return new(path, major);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or OperationCanceledException or FormatException) { ct.ThrowIfCancellationRequested(); return null; }
    }
    public static async Task<IReadOnlyList<JavaRuntime>> DiscoverJavaAsync(CancellationToken ct = default)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (File.Exists(Path.Combine(dir, "java.exe"))) candidates.Add(Path.Combine(dir, "java.exe"));
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (javaHome is not null) candidates.Add(Path.Combine(javaHome, "bin", "java.exe"));
        foreach (var root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Eclipse Adoptium"), Path.Combine(Storage.DefaultDataDirectory, "runtimes") })
            if (Directory.Exists(root)) foreach (var dir in Directory.EnumerateDirectories(root)) candidates.Add(Path.Combine(dir, "bin", "java.exe"));
        var results = new List<JavaRuntime>();
        foreach (var candidate in candidates) if (await ProbeJavaAsync(candidate, ct) is JavaRuntime runtime) results.Add(runtime);
        return results;
    }
    public async Task<Process> LaunchAsync(GameInstance instance, LaunchIdentity identity, Action<string>? log = null, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, string? authServer = null)
    {
        await RepairAsync(instance.VersionId, progress, ct);
        var version = ReadVersion(instance.VersionId);
        await NormalizeLibrariesAsync(version, ct);
        var options = instance.Launch ?? new LaunchOptions(); options.Validate();
        var required = version["javaVersion"]?["majorVersion"]?.GetValue<int>() ?? 8;
        var manual = instance.JavaPath ?? (!settings.AutoJava ? settings.JavaPath : "");
        var runtime = !string.IsNullOrWhiteSpace(manual) ? await ProbeJavaAsync(manual, ct) : (await DiscoverJavaAsync(ct)).Where(j => j.Major == required).FirstOrDefault();
        if (runtime is null && settings.AutoJava && string.IsNullOrWhiteSpace(manual)) runtime = await InstallJavaAsync(required, progress, ct);
        if (runtime is null) throw new InvalidOperationException($"未找到 Java {required}，请在设置中指定兼容的 Java 可执行文件。");
        if (runtime.Major < required) throw new InvalidOperationException($"此版本至少需要 Java {required}。");
        var store = new InstanceStore(Root);
        var game = store.GameDirectory(instance);
        Directory.CreateDirectory(game);
        var legacyAssets = PrepareLegacyAssets(version, game, ct);
        var id = instance.VersionId;
        var jarId = version["jar"]?.GetValue<string>() ?? version["inheritsFrom"]?.GetValue<string>() ?? id;
        var libraries = Libraries(version).Where(l => !l.Native).Select(l => l.File.Path).Append(Storage.Child(Root, $"versions/{Storage.Id(jarId)}/{jarId}.jar"));
        var replacements = new Dictionary<string, string>
        {
            ["auth_player_name"] = identity.Name, ["auth_uuid"] = identity.Id, ["auth_access_token"] = identity.AccessToken,
            ["auth_session"] = identity.AccessToken, ["user_type"] = identity.UserType, ["user_properties"] = "{}",
            ["version_name"] = id, ["version_type"] = version["type"]?.GetValue<string>() ?? "release",
            ["game_directory"] = game, ["assets_root"] = Path.Combine(Root, "assets"),
            ["game_assets"] = legacyAssets ?? Path.Combine(Root, "assets"),
            ["assets_index_name"] = version["assetIndex"]?["id"]?.GetValue<string>() ?? "",
            ["natives_directory"] = Storage.Child(Root, $"versions/{Storage.Id(id)}/natives"),
            ["launcher_name"] = "NorthStar", ["launcher_version"] = "0.2", ["classpath"] = string.Join(Path.PathSeparator, libraries),
            ["classpath_separator"] = Path.PathSeparator.ToString(), ["library_directory"] = Path.Combine(Root, "libraries"),
            ["auth_xuid"] = identity.Xuid, ["clientid"] = identity.ClientId
        };
        string Expand(string text) => Regex.Replace(text, @"\$\{([^}]+)\}", m => replacements.TryGetValue(m.Groups[1].Value, out var replacement) ? replacement : throw new InvalidDataException("未知启动参数：" + m.Value));
        var start = new ProcessStartInfo(runtime.Path) { WorkingDirectory = game, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        var availableGiB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024d * 1024 * 1024);
        var memory = instance.Memory ?? (uint)(Math.Clamp(settings.AutoMemory ? Math.Floor(availableGiB / 2) : settings.MemoryGiB, 1, 32) * 1024);
        if (memory is < 512 or > 65536) throw new ArgumentException("实例内存应为 512–65536 MiB。");
        start.ArgumentList.Add($"-Xmx{memory}M");
        foreach (var argument in options.JvmArguments) start.ArgumentList.Add(argument);
        if (authServer is not null)
        {
            var metadata = await downloader.JsonAsync("https://authlib-injector.yushi.moe/artifact/latest.json", ct);
            var agentUrl = Downloader.WebUri(metadata["download_url"]!.GetValue<string>());
            if (agentUrl.Host != "authlib-injector.yushi.moe") throw new InvalidDataException("认证代理下载来源无效。");
            var hash = metadata["checksums"]!["sha256"]!.GetValue<string>();
            if (!Regex.IsMatch(hash, "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("认证代理校验信息无效。");
            var agentPath = Storage.Child(Storage.DefaultDataDirectory, "authlib-injector/" + hash + ".jar");
            await downloader.FileAsync(new(agentUrl.AbsoluteUri, agentPath, hash, Algorithm: "SHA256"), ct);
            start.ArgumentList.Add("-javaagent:" + agentPath + "=" + Downloader.WebUri(authServer).AbsoluteUri);
        }
        if (version["arguments"]?["jvm"] is JsonArray jvm)
            foreach (var argument in Arguments(jvm)) start.ArgumentList.Add(Expand(argument));
        else
        {
            start.ArgumentList.Add("-Djava.library.path=" + replacements["natives_directory"]);
            start.ArgumentList.Add("-cp"); start.ArgumentList.Add(replacements["classpath"]);
        }
        if (version["logging"]?["client"] is JsonNode logging)
            start.ArgumentList.Add(logging["argument"]!.GetValue<string>().Replace("${path}", Storage.Child(Root, "assets/log_configs/" + Storage.Id(logging["file"]!["id"]!.GetValue<string>()))));
        start.ArgumentList.Add(version["mainClass"]!.GetValue<string>());
        if (version["arguments"]?["game"] is JsonArray arguments)
            foreach (var argument in Arguments(arguments)) start.ArgumentList.Add(Expand(argument));
        else
            foreach (Match part in Regex.Matches(version["minecraftArguments"]!.GetValue<string>(), "\"([^\"]*)\"|([^ ]+)")) start.ArgumentList.Add(Expand(part.Groups[1].Success ? part.Groups[1].Value : part.Groups[2].Value));
        if (options.CustomResolution) { start.ArgumentList.Add("--width"); start.ArgumentList.Add(options.Width.ToString()); start.ArgumentList.Add("--height"); start.ArgumentList.Add(options.Height.ToString()); }
        if (options.Fullscreen) start.ArgumentList.Add("--fullscreen");
        foreach (var argument in options.GameArguments) start.ArgumentList.Add(argument);
        ct.ThrowIfCancellationRequested();
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        string Redact(string line) => identity.AccessToken.Length > 8 ? line.Replace(identity.AccessToken, "[redacted]", StringComparison.Ordinal) : line;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) log?.Invoke(Redact(e.Data)); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) log?.Invoke(Redact(e.Data)); };
        process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
        instance.LastPlayed = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); store.Save(instance);
        return process;
    }
    public static IEnumerable<string> Arguments(JsonArray array)
    {
        foreach (var node in array)
            if (node is JsonValue value) yield return value.GetValue<string>();
            else if (node is JsonObject conditional && Allowed(conditional["rules"]))
            {
                if (conditional["value"] is JsonArray values) foreach (var entry in values) yield return entry!.GetValue<string>();
                else yield return conditional["value"]!.GetValue<string>();
            }
    }
    private string? PrepareLegacyAssets(JsonObject version, string? game, CancellationToken ct)
    {
        if (version["assetIndex"]?["id"]?.GetValue<string>() is not string id) return null;
        var indexPath = Storage.Child(Root, $"assets/indexes/{Storage.Id(id)}.json");
        if (!File.Exists(indexPath)) return null;
        var index = JsonNode.Parse(File.ReadAllText(indexPath))!;
        var virtualAssets = index["virtual"]?.GetValue<bool>() == true;
        var resources = index["map_to_resources"]?.GetValue<bool>() == true && game is not null;
        if (!virtualAssets && !resources) return null;
        var directory = virtualAssets ? Storage.Child(Root, $"assets/virtual/{Storage.Id(id)}") : null;
        foreach (var (name, asset) in index["objects"]!.AsObject())
        {
            ct.ThrowIfCancellationRequested();
            var hash = asset!["hash"]!.GetValue<string>();
            if (!Regex.IsMatch(hash, "^[0-9a-f]{40}$")) throw new InvalidDataException("资源哈希无效。");
            var source = Storage.Child(Root, $"assets/objects/{hash[..2]}/{hash}");
            foreach (var targetRoot in new[] { directory, resources ? Path.Combine(game!, "resources") : null }.Where(p => p is not null))
            {
                var destination = Storage.Child(targetRoot!, name); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: true);
            }
        }
        return directory;
    }
}

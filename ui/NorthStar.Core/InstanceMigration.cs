using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

internal sealed record MigrationFile(string Source, string Relative, long Size, long Modified, string Hash, bool Directory = false);
public sealed class InstanceMigrationPlan
{
    internal InstanceMigrationPlan(string source, string sourceGame, string target, string original, string instance, IReadOnlyList<MigrationFile> files, int runtimeFiles, IReadOnlyList<string> warnings)
    {
        Source = source; SourceGame = sourceGame; Target = target; Original = original; Instance = instance; Files = files; RuntimeFiles = runtimeFiles; Warnings = warnings;
        var metadata = JsonSerializer.Deserialize<GameInstance>(instance, Storage.Json)!; Name = metadata.Name; InstanceId = metadata.Id;
        Bytes = files.Sum(file => file.Size); ContentFiles = files.Count(file => !file.Directory) - runtimeFiles;
    }
    public string Source { get; }
    public string SourceGame { get; }
    public string Target { get; }
    internal string Original { get; }
    internal string Instance { get; }
    internal IReadOnlyList<MigrationFile> Files { get; }
    public string Name { get; }
    public string InstanceId { get; }
    public int RuntimeFiles { get; }
    public int ContentFiles { get; }
    public long Bytes { get; }
    public IReadOnlyList<string> Warnings { get; }
}

public sealed class InstanceMigrationService(LauncherWorkspace workspace)
{
    private static bool Inside(string child, string parent) => string.Equals(child, parent, StringComparison.OrdinalIgnoreCase) || child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    public static IReadOnlyList<GameInstance> Scan(string source)
    {
        source = GameDirectories.Normalize(source);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("来源游戏目录不存在。");
        foreach (var name in new[] { "instances", "versions" })
        {
            var container = Storage.Child(source, name);
            if (Directory.Exists(container))
                foreach (var directory in Directory.EnumerateDirectories(container)) Storage.Child(container, Path.GetFileName(directory) + "/migration-scan-check");
        }
        return new InstanceStore(source).List();
    }
    public Task<InstanceMigrationPlan> PrepareAsync(string source, GameInstance instance, CancellationToken ct = default)
    {
        var target = workspace.Settings.GameDirectory;
        return workspace.MaintainAsync(target, () => PrepareCoreAsync(source, target, instance, null, ct), ct);
    }
    private static async Task<InstanceMigrationPlan> PrepareCoreAsync(string source, string target, GameInstance expected, string? targetId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); source = GameDirectories.Normalize(source); target = GameDirectories.Normalize(target);
        if (Inside(source, target) || Inside(target, source)) throw new InvalidOperationException("来源与目标不能相同或互相包含；如需复用请直接添加游戏目录。");
        var store = new InstanceStore(source);
        var original = Scan(source).SingleOrDefault(instance => instance.Id == expected.Id) ?? throw new InvalidOperationException("来源实例不存在。");
        var snapshot = JsonSerializer.Serialize(original, Storage.Json);
        if (snapshot != JsonSerializer.Serialize(expected, Storage.Json)) throw new InvalidOperationException("来源实例已变化，请重新扫描。");
        var game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.GameDirectory(original)));
        var standardLayout = original.Id == "external-" + original.VersionId && !File.Exists(store.Metadata(original)) && !InstanceStore.ContentDirectories.Concat(InstanceStore.ContentFiles).Any(relative => File.Exists(Storage.Child(game, relative)) || Directory.Exists(Storage.Child(game, relative)));
        if (standardLayout) game = source;
        if (!Inside(game, source)) throw new InvalidOperationException("实例游戏路径指向来源目录之外，请先在原启动器整理目录。");
        Storage.Child(game, "migration-path-check");
        var oldDisabled = Storage.Child(game, ".nscl/disabled");
        if (Directory.Exists(oldDisabled) && Directory.EnumerateFileSystemEntries(oldDisabled).Any()) throw new InvalidOperationException("来源包含尚未转换的 Rust 内部禁用模组，请先在原启动器恢复为普通模组文件后再迁入。");
        var copy = JsonSerializer.Deserialize<GameInstance>(snapshot, Storage.Json)!;
        copy.Id = targetId ?? (original.Id.StartsWith("pack-", StringComparison.Ordinal) || File.Exists(Storage.Child(game, ".nscl-pack.json")) ? "pack-" : "instance-") + Guid.NewGuid().ToString("N");
        copy.Name = original.Name.Length > 60 ? original.Name[..60] + "（迁入）" : original.Name + "（迁入）";
        copy.Isolation = "isolated"; copy.GamePath = null; copy.Pinned = false; copy.LastPlayed = null; copy.Launch?.Validate();
        var instancePath = Storage.Child(target, "instances/" + Storage.Id(copy.Id));
        if (File.Exists(instancePath) || Directory.Exists(instancePath)) throw new IOException("目标实例目录已存在，请重新预览。");
        var sourceSettings = new LauncherSettings { GameDirectory = source };
        using var downloader = new Downloader(sourceSettings);
        var runtime = await new MinecraftService(sourceSettings, downloader).RuntimeFilesForCopyAsync(original.VersionId, ct);
        var files = new Dictionary<string, MigrationFile>(StringComparer.OrdinalIgnoreCase);
        async Task Add(string path, string relative, bool directory = false)
        {
            ct.ThrowIfCancellationRequested();
            Storage.Child(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            Storage.Child(target, relative);
            MigrationFile entry;
            if (directory) entry = new(path, relative, 0, 0, "", true);
            else
            {
                var before = new FileInfo(path); var size = before.Length; var modified = before.LastWriteTimeUtc.Ticks;
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
                var after = new FileInfo(path);
                if (size != after.Length || modified != after.LastWriteTimeUtc.Ticks) throw new IOException("来源文件在预览时变化，请退出游戏后重新预览。");
                entry = new(path, relative, size, modified, hash);
            }
            if (files.TryGetValue(relative, out var previous) && previous != entry) throw new InvalidDataException("迁入路径重名或大小写冲突。");
            files[relative] = entry;
            if (files.Count > 200_000) throw new InvalidDataException("迁入文件数量超过限制。");
        }
        foreach (var file in runtime.Files)
        {
            if (!Inside(file, source)) throw new InvalidDataException("运行文件超出来源目录。");
            await Add(file, Path.GetRelativePath(source, file).Replace('\\', '/'));
        }
        var runtimeCount = files.Count;
        var roots = InstanceStore.ContentDirectories.Concat(InstanceStore.ContentFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var receiptPath = Storage.Child(game, ".nscl-pack.json");
        var packPaths = new List<string>();
        if (File.Exists(receiptPath)) packPaths.AddRange(Storage.Read<PackReceipt>(receiptPath, () => throw new InvalidDataException("整合包记录无效。")).Files.Keys);
        var registryPath = Storage.Child(game, ".nscl-content.json");
        if (File.Exists(registryPath))
        {
            var registry = JsonNode.Parse(await File.ReadAllTextAsync(registryPath, ct));
            if (registry?["pack"]?["files"] is JsonArray packFiles)
                foreach (var item in packFiles) packPaths.Add(item is JsonValue ? item.GetValue<string>() : item?["path"]?.GetValue<string>() ?? throw new InvalidDataException("整合包文件路径无效。"));
        }
        foreach (var path in packPaths)
        {
            Storage.Child(game, path);
            var first = path.Split('/')[0];
            if (new[] { ".nscl", "logs", "crash-reports", "cache", "versions", "libraries", "assets", "accounts.json", "settings.json", "nscl-accounts.json", "nscl-settings.json", "nscl-instance.json" }.Contains(first, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("整合包引用了启动器、凭据或运行目录，不能复制迁入。");
            roots.Add(first);
        }
        if (roots.Count > 512) throw new InvalidDataException("迁入内容根目录超过限制。");
        async Task Walk(string relative, int depth)
        {
            ct.ThrowIfCancellationRequested(); if (depth > 64) throw new InvalidDataException("迁入内容层级超过限制。");
            var path = Storage.Child(game, relative);
            if (Directory.Exists(path))
            {
                await Add(path, $"instances/{copy.Id}/{relative}", true);
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) await Walk(relative + "/" + Path.GetFileName(child), depth + 1);
            }
            else if (File.Exists(path)) await Add(path, $"instances/{copy.Id}/{relative}");
        }
        foreach (var relative in roots.Order(StringComparer.OrdinalIgnoreCase)) await Walk(relative, 0);
        if (snapshot != JsonSerializer.Serialize(Scan(source).Single(instance => instance.Id == original.Id), Storage.Json)) throw new InvalidOperationException("来源实例在预览时变化。");
        var entries = files.Values.OrderBy(file => file.Relative, StringComparer.OrdinalIgnoreCase).ToArray();
        await CheckTargetsAsync(target, entries, ct);
        var warnings = runtime.Warnings.ToList();
        if (standardLayout) warnings.Insert(0, "此版本没有独立游戏内容，按标准 .minecraft 布局复制来源根目录中的游戏内容；请核对内容目录。");
        return new(source, game, target, snapshot, JsonSerializer.Serialize(copy, Storage.Json), Array.AsReadOnly(entries), runtimeCount, warnings.AsReadOnly());
    }
    private static async Task<bool> MatchesAsync(string path, MigrationFile file, CancellationToken ct) => File.Exists(path) && await Downloader.ValidAsync(path, file.Hash, file.Size, "SHA256", ct);
    private static async Task CheckTargetsAsync(string target, IEnumerable<MigrationFile> files, CancellationToken ct)
    {
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested(); var destination = Storage.Child(target, file.Relative);
            for (var parent = Path.GetDirectoryName(destination); parent is not null && Inside(parent, target); parent = Path.GetDirectoryName(parent))
                if (File.Exists(parent)) throw new IOException("目标父目录被同名文件占用：" + file.Relative);
            if (file.Directory) { if (File.Exists(destination)) throw new IOException("目标存在同名文件，不会覆盖：" + file.Relative); continue; }
            if (Directory.Exists(destination) || File.Exists(destination) && !await MatchesAsync(destination, file, ct)) throw new IOException("目标存在不同内容的文件，不会覆盖：" + file.Relative);
        }
    }
    public Task<GameInstance> ApplyAsync(InstanceMigrationPlan plan, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) => workspace.MaintainAsync(plan.Target, async () =>
    {
        async Task ValidateSource()
        {
            var observed = await PrepareCoreAsync(plan.Source, plan.Target, JsonSerializer.Deserialize<GameInstance>(plan.Original, Storage.Json)!, plan.InstanceId, ct);
            if (observed.Original != plan.Original || observed.Instance != plan.Instance || observed.SourceGame != plan.SourceGame || !observed.Files.SequenceEqual(plan.Files)) throw new IOException("来源文件或内容清单在预览后变化，请重新预览。");
        }
        await ValidateSource();
        var stage = Storage.Child(plan.Target, ".nscl/import-stage/" + Guid.NewGuid().ToString("N"));
        var published = new List<MigrationFile>();
        try
        {
            long completed = 0;
            foreach (var file in plan.Files)
            {
                ct.ThrowIfCancellationRequested(); var staged = Storage.Child(stage, file.Relative);
                if (file.Directory) { Directory.CreateDirectory(staged); continue; }
                Storage.Child(Path.GetDirectoryName(file.Source)!, Path.GetFileName(file.Source));
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                await using (var input = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true))
                await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true)) { await input.CopyToAsync(output, ct); await output.FlushAsync(ct); }
                if (!await MatchesAsync(staged, file, ct)) throw new IOException("复制时来源文件变化，请重新预览。");
                File.SetLastWriteTimeUtc(staged, new DateTime(file.Modified, DateTimeKind.Utc));
                completed += file.Size; progress?.Report(new("复制迁入文件", completed, plan.Bytes));
            }
            await ValidateSource();
            var copy = JsonSerializer.Deserialize<GameInstance>(plan.Instance, Storage.Json)!;
            var stagedInstance = Storage.Child(stage, "instances/" + copy.Id); Directory.CreateDirectory(stagedInstance);
            Storage.Write(Storage.Child(stagedInstance, "nscl-instance.json"), copy);
            foreach (var file in plan.Files.Where(file => !file.Relative.StartsWith("instances/", StringComparison.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested(); var destination = Storage.Child(plan.Target, file.Relative);
                if (await MatchesAsync(destination, file, ct)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(Storage.Child(stage, file.Relative), destination, overwrite: false); published.Add(file);
                progress?.Report(new("发布迁入运行文件", published.Count, plan.RuntimeFiles));
            }
            ct.ThrowIfCancellationRequested();
            var final = Storage.Child(plan.Target, "instances/" + copy.Id); Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            Directory.Move(stagedInstance, final);
            return copy;
        }
        catch
        {
            foreach (var file in published.AsEnumerable().Reverse())
            {
                var path = Storage.Child(plan.Target, file.Relative);
                if (await MatchesAsync(path, file, CancellationToken.None)) File.Delete(path);
            }
            throw;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                // Validate the generated staging tree before recursive cleanup; never follow inserted links.
                try { foreach (var path in Storage.Files(stage)) Storage.Child(stage, Path.GetRelativePath(stage, path).Replace('\\', '/')); Directory.Delete(stage, recursive: true); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }, ct);
}

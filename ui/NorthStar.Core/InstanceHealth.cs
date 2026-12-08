using System.Text.Json;

namespace NorthStar.Core;

public sealed record HealthCheck(string Title, bool Passed, string Detail);
public sealed class HealthRepairPlan
{
    internal HealthRepairPlan(string root, string id, string instance, string settings, string metadata)
    { Root = root; InstanceId = id; InstanceSnapshot = instance; SettingsSnapshot = settings; Metadata = metadata; }
    public string Root { get; }
    public string InstanceId { get; }
    internal string InstanceSnapshot { get; }
    internal string SettingsSnapshot { get; }
    internal string Metadata { get; }
}
public sealed record InstanceHealthReport(string Name, IReadOnlyList<HealthCheck> Checks, IReadOnlyList<string> Warnings, HealthRepairPlan? RepairPlan)
{
    public bool Passed => Checks.All(check => check.Passed);
}

public sealed class InstanceHealthService(LauncherWorkspace workspace)
{
    private string SettingsSnapshot() => JsonSerializer.Serialize(new { workspace.Settings.GameDirectory, workspace.Settings.AutoJava, workspace.Settings.JavaPath, workspace.Settings.AutoMemory, workspace.Settings.MemoryGiB, workspace.Settings.Launch, workspace.Settings.SourceIndex, workspace.Settings.CustomSource }, Storage.Json);
    private GameInstance Current(string id) => workspace.Instances.List().SingleOrDefault(instance => instance.Id == id) ?? throw new InvalidOperationException("实例已移除，请刷新后重新检查。");
    public Task<InstanceHealthReport> InspectAsync(GameInstance instance, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var root = workspace.Settings.GameDirectory;
        return workspace.MaintainAsync(root, () => InspectCoreAsync(instance, progress, ct), ct);
    }
    private async Task<InstanceHealthReport> InspectCoreAsync(GameInstance instance, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = JsonSerializer.Serialize(instance, Storage.Json);
        if (snapshot != JsonSerializer.Serialize(Current(instance.Id), Storage.Json)) throw new InvalidOperationException("实例设置已变化，请重新选择。");
        var root = workspace.Settings.GameDirectory; var settings = SettingsSnapshot();
        var checks = new List<HealthCheck>(); var warnings = new List<string>(); string? metadata = null; var repair = false; var versionValid = false;
        async Task Check(string title, Func<Task<string>> action)
        {
            ct.ThrowIfCancellationRequested(); progress?.Report(new(title));
            try { checks.Add(new(title, true, await action())); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                var detail = error switch
                {
                    FileNotFoundException or DirectoryNotFoundException => "缺少检查所需的文件或目录，请在原启动器修复或重新安装该版本。",
                    JsonException => "配置 JSON 已损坏或格式无效，请修复对应配置文件。",
                    _ => error.Message
                };
                checks.Add(new(title, false, detail));
            }
        }
        await Check("游戏目录与磁盘", () =>
        {
            var directory = workspace.Instances.GameDirectory(instance);
            Storage.Child(directory, "health-path-check"); Directory.CreateDirectory(directory);
            var probe = Storage.Child(directory, ".nscl-health-" + Guid.NewGuid().ToString("N"));
            try { using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None); stream.WriteByte(0); }
            finally { if (File.Exists(probe)) File.Delete(probe); }
            var available = new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
            if (available < 512L * 1024 * 1024) throw new IOException("磁盘可用空间不足 512 MiB。");
            return Task.FromResult($"目录可写；所在磁盘可用 {available / 1073741824d:F1} GiB。");
        });
        await Check("版本配置", () =>
        {
            metadata = workspace.Minecraft.HealthMetadataFingerprint(instance.VersionId);
            var version = workspace.Minecraft.ReadVersion(instance.VersionId);
            if (string.IsNullOrWhiteSpace(version["mainClass"]?.GetValue<string>())) throw new InvalidDataException("版本配置缺少游戏入口类。");
            versionValid = true;
            return Task.FromResult("版本与继承配置可读取；此检查不验证元数据的原始发布签名。");
        });
        await Check("Java 运行环境", async () =>
        {
            if (!versionValid) throw new InvalidOperationException("版本配置不可用，修复后才能确定所需的 Java 版本。");
            var version = workspace.Minecraft.ReadVersion(instance.VersionId);
            var required = version["javaVersion"]?["majorVersion"]?.GetValue<int>() ?? 8;
            if (required < 1) throw new InvalidDataException("Java 主版本无效。");
            var manual = instance.JavaPath ?? (!workspace.Settings.AutoJava ? workspace.Settings.JavaPath : "");
            var runtime = !string.IsNullOrWhiteSpace(manual) ? await MinecraftService.ProbeJavaAsync(manual, ct) : (await MinecraftService.DiscoverJavaAsync(ct)).FirstOrDefault(java => java.Major == required);
            if (runtime is null || runtime.Major < required) throw new InvalidOperationException($"未找到兼容 Java {required}。请在实例或全局设置中选择 Java；自动模式下启动游戏时可下载所需运行时。");
            return $"Java {runtime.Major} · {runtime.Path}（游戏要求至少 Java {required}）。";
        });
        await Check("启动参数与内存", () =>
        {
            LaunchOptions.Effective(workspace.Settings, instance).Validate();
            var availableGiB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824d;
            if (!workspace.Settings.AutoMemory && (!double.IsFinite(workspace.Settings.MemoryGiB) || workspace.Settings.MemoryGiB < 1 || workspace.Settings.MemoryGiB > 32) && instance.Memory is null) throw new ArgumentException("全局内存应为 1–32 GiB。");
            var memory = instance.Memory ?? (uint)(Math.Clamp(workspace.Settings.AutoMemory ? Math.Floor(availableGiB / 2) : workspace.Settings.MemoryGiB, 1, 32) * 1024);
            if (memory is < 512 or > 65536) throw new ArgumentException("实例内存应为 512–65536 MiB。");
            if (memory > availableGiB * 1024) throw new InvalidOperationException("配置的游戏内存超过当前进程可用内存预算，请调低内存设置。");
            return Task.FromResult($"预计分配 {memory} MiB；启动参数通过校验。内存预算会随系统状态变化。");
        });
        await Check("游戏文件完整性", async () =>
        {
            if (!versionValid) throw new InvalidOperationException("版本配置不可用，请先修复或重新安装该版本，再校验游戏文件。");
            var result = await workspace.Minecraft.InspectFilesAsync(instance.VersionId, progress, ct);
            warnings.AddRange(result.Warnings); repair = result.RepairAvailable;
            if (result.Problems.Count > 0) throw new InvalidDataException($"{result.Problems.Count} 项缺失或损坏（已检查 {result.CheckedFiles} 个文件）：\n" + string.Join('\n', result.Problems.Take(50)));
            return $"已检查 {result.CheckedFiles} 个运行文件。";
        });
        await Check("受管模组依赖与兼容性", async () =>
        {
            if (!versionValid) throw new InvalidOperationException("版本配置不可用，修复后再检查模组目标版本与依赖。");
            var audit = await new ManagedContentService(workspace).CheckAsync(instance, ct); warnings.AddRange(audit.Warnings);
            if (audit.Errors.Count > 0) throw new InvalidDataException(string.Join('\n', audit.Errors.Take(50)));
            return "未发现受管记录中的依赖、目标版本和文件校验错误。";
        });
        warnings.Add("健康检查不登录或刷新账号，不验证服务器连通性；模组检查不覆盖所有 JAR 内版本范围或运行期问题。文件修复不会更改账号、Java 设置或模组。");
        ct.ThrowIfCancellationRequested(); workspace.RequireGameDirectory(root);
        if (snapshot != JsonSerializer.Serialize(Current(instance.Id), Storage.Json) || settings != SettingsSnapshot() || metadata is not null && metadata != workspace.Minecraft.HealthMetadataFingerprint(instance.VersionId)) throw new InvalidOperationException("检查期间配置已变化，请重新检查。");
        var plan = repair && metadata is not null ? new HealthRepairPlan(root, instance.Id, snapshot, settings, metadata) : null;
        return new(instance.Name, checks, warnings.Distinct().ToArray(), plan);
    }
    public Task<InstanceHealthReport> RepairAsync(HealthRepairPlan plan, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) => workspace.MaintainAsync(plan.Root, async () =>
    {
        ct.ThrowIfCancellationRequested(); var instance = Current(plan.InstanceId);
        if (JsonSerializer.Serialize(instance, Storage.Json) != plan.InstanceSnapshot || SettingsSnapshot() != plan.SettingsSnapshot || workspace.Minecraft.HealthMetadataFingerprint(instance.VersionId) != plan.Metadata) throw new InvalidOperationException("实例设置、下载来源或版本配置已变化，请重新检查并确认修复。");
        await workspace.Minecraft.RepairAsync(instance.VersionId, progress, ct);
        return await InspectCoreAsync(instance, progress, ct);
    }, ct);
}

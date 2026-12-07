using System.Security.Cryptography;

namespace NorthStar.Core;

public sealed record PackReceipt(string Name, string Version, Dictionary<string, string> Files);
public sealed record PackUpdatePlan(GameInstance Instance, GameInstance Prepared, string PreviousVersion, string NextVersion, IReadOnlyList<string> Changes, IReadOnlyList<string> Conflicts, Dictionary<string, string?> Observed);

public sealed class PackUpdateService(LauncherWorkspace workspace)
{
    private static bool Protected(string path) => path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("screenshots/", StringComparison.OrdinalIgnoreCase) || path is "options.txt" or "optionsof.txt" or "optionsshaders.txt" or "servers.dat" or "servers.dat_old";
    private static async Task<string?> HashAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        await using var input = File.OpenRead(path); return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
    }
    public async Task<PackUpdatePlan> PrepareAsync(GameInstance instance, string nextPack, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        if (instance.Isolation != "isolated" || instance.GamePath is not null) throw new InvalidOperationException("整合包升级需要独立实例。");
        var directory = workspace.Instances.GameDirectory(instance);
        var receiptPath = Path.Combine(directory, ".nscl-pack.json");
        if (!File.Exists(receiptPath)) throw new InvalidOperationException("此实例没有新核心的整合包记录，请先将新版整合包作为独立实例导入。");
        var previous = Storage.Read<PackReceipt>(receiptPath, () => throw new InvalidDataException("整合包记录无效。"));
        var prepared = await workspace.Content.ImportPackAsync(nextPack, progress, ct, register: false);
        var nextDirectory = workspace.Instances.GameDirectory(prepared);
        var next = Storage.Read<PackReceipt>(Path.Combine(nextDirectory, ".nscl-pack.json"), () => throw new InvalidDataException("新整合包记录无效。"));
        var conflicts = new List<string>(); var changes = new List<string>(); var observed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!previous.Name.Equals(next.Name, StringComparison.OrdinalIgnoreCase)) conflicts.Add($"整合包名称不同：{previous.Name} → {next.Name}");
        foreach (var relative in previous.Files.Keys.Concat(next.Files.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Protected(relative)) continue;
            var path = Storage.Child(directory, relative);
            var current = await HashAsync(path, ct); observed[relative] = current;
            previous.Files.TryGetValue(relative, out var oldHash); next.Files.TryGetValue(relative, out var nextHash);
            if (oldHash == nextHash) continue;
            changes.Add((oldHash is null ? "新增 " : nextHash is null ? "移除 " : "替换 ") + relative);
            if (current != oldHash && current != nextHash) conflicts.Add("本地文件已修改或为自行添加：" + relative);
        }
        observed[".nscl-pack.json"] = await HashAsync(receiptPath, ct);
        return new(instance, prepared, previous.Version, next.Version, changes, conflicts, observed);
    }
    public async Task ApplyAsync(PackUpdatePlan plan, bool replaceModified, CancellationToken ct = default)
    {
        if (plan.Conflicts.Count > 0 && !replaceModified) throw new InvalidOperationException("存在本地修改，请确认冲突后再升级。");
        var directory = workspace.Instances.GameDirectory(plan.Instance);
        var currentInstance = workspace.Instances.List().FirstOrDefault(i => i.Id == plan.Instance.Id);
        if (currentInstance is null || currentInstance.VersionId != plan.Instance.VersionId || currentInstance.Isolation != plan.Instance.Isolation) throw new IOException("实例元数据在预览后发生变化，请重新准备升级。");
        var prepared = workspace.Instances.GameDirectory(plan.Prepared);
        foreach (var (relative, hash) in plan.Observed)
            if (await HashAsync(Storage.Child(directory, relative), ct) != hash) throw new IOException("实例文件在预览后发生变化，请重新预览升级。");
        var previous = Storage.Read<PackReceipt>(Path.Combine(directory, ".nscl-pack.json"), () => throw new InvalidDataException());
        var next = Storage.Read<PackReceipt>(Path.Combine(prepared, ".nscl-pack.json"), () => throw new InvalidDataException());
        await workspace.Instances.BackupAsync(plan.Instance, ct);
        var rollback = Storage.Child(workspace.Settings.GameDirectory, ".nscl/pack-rollback/" + Guid.NewGuid().ToString("N"));
        var moved = new List<string>(); var added = new List<string>();
        var oldVersion = plan.Instance.VersionId; var oldLoader = plan.Instance.Loader;
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var relative in previous.Files.Keys.Concat(next.Files.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Append(".nscl-pack.json"))
            {
                if (Protected(relative)) continue;
                if (relative != ".nscl-pack.json" && previous.Files.GetValueOrDefault(relative) == next.Files.GetValueOrDefault(relative)) continue;
                var target = Storage.Child(directory, relative);
                if (File.Exists(target))
                {
                    var old = Storage.Child(rollback, relative); Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                    File.Move(target, old); moved.Add(relative);
                }
                var source = Storage.Child(prepared, relative);
                if (File.Exists(source)) { Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(source, target, overwrite: false); added.Add(relative); }
            }
            plan.Instance.VersionId = plan.Prepared.VersionId; plan.Instance.Loader = plan.Prepared.Loader;
            workspace.Instances.Save(plan.Instance);
        }
        catch
        {
            foreach (var relative in added)
            {
                var target = Storage.Child(directory, relative);
                if (File.Exists(target)) File.Delete(target);
            }
            foreach (var relative in moved) File.Move(Storage.Child(rollback, relative), Storage.Child(directory, relative));
            plan.Instance.VersionId = oldVersion; plan.Instance.Loader = oldLoader;
            throw;
        }
    }
}

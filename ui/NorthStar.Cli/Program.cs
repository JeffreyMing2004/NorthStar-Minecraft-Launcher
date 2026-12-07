using System.Text.Json;
using NorthStar.Core;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var ct = cancellation.Token;
try
{
    var arguments = args.ToList();
    string? Option(string flag)
    {
        var index = arguments.IndexOf(flag);
        if (index < 0) return null;
        if (index + 1 >= arguments.Count) throw new ArgumentException("缺少参数：" + flag);
        var value = arguments[index + 1]; arguments.RemoveRange(index, 2); return value;
    }
    bool Flag(string flag) => arguments.Remove(flag);
    var data = Option("--data-dir") ?? Environment.GetEnvironmentVariable("NSCL_TEST_DATA_DIRECTORY");
    using var workspace = new LauncherWorkspace(data);
    if (Option("--game-dir") is string gameDirectory) workspace.Settings.GameDirectory = Path.GetFullPath(gameDirectory);
    if (Option("--java") is string java) { workspace.Settings.JavaPath = java; workspace.Settings.AutoJava = false; }
    if (Option("--source") is string source) workspace.Settings.SourceIndex = source switch { "official" => 1, "bmclapi" => 0, "custom" => 2, _ => throw new ArgumentException("下载源应为 official/bmclapi/custom。") };
    if (Option("--mirror") is string mirror) { Downloader.WebUri(mirror); workspace.Settings.SourceIndex = 2; workspace.Settings.CustomSource = mirror; }
    if (Option("--download-threads") is string threads) workspace.Settings.DownloadThreads = Math.Clamp(int.Parse(threads), 1, 16);
    var loader = Option("--loader") ?? "原版";
    loader = loader.ToLowerInvariant() switch { "forge" => "Forge", "fabric" => "Fabric", "quilt" => "Quilt", "neoforge" => "NeoForge", "vanilla" => "原版", _ => loader };
    var loaderVersion = Option("--loader-version");
    var username = Option("--username"); var offline = Flag("--offline");
    var limit = int.Parse(Option("--limit") ?? "30");
    var command = arguments.FirstOrDefault() ?? "help";
    var operand = arguments.Skip(1).FirstOrDefault();
    if (arguments.Skip(1).Any(a => a.StartsWith("--"))) throw new ArgumentException("未知参数：" + string.Join(' ', arguments.Skip(1).Where(a => a.StartsWith("--"))));
    var progress = new Progress<DownloadProgress>(p => Console.Error.WriteLine(p.Total > 0 ? $"{p.Stage} {p.Completed}/{p.Total}" : p.Stage));
    GameInstance Instance() => workspace.Instances.List().FirstOrDefault(i => i.Id == operand || i.VersionId == operand) ?? throw new ArgumentException("找不到此实例或版本。");
    PlayerAccount Account()
    {
        if (offline || username is not null)
        {
            var name = username ?? "NSCLPlayer"; return new() { Name = name, Id = Storage.OfflineUuid(name), Kind = "offline" };
        }
        return workspace.Accounts.FirstOrDefault(a => a.Id == workspace.Settings.SelectedAccount) ?? throw new InvalidOperationException("请登录账号，或显式使用 --offline / --username。");
    }
    switch (command)
    {
        case "help": case "--help":
            Console.WriteLine("NorthStar .NET 客户端工具\n命令：list [搜索词]、install <MC版本>、installed、instances、java、login-device、inspect <实例>、launch <实例>、backup <实例>、import-pack <文件>、host <端口>、join <房间码>\n参数：--data-dir PATH、--game-dir PATH、--java PATH、--source official|bmclapi|custom、--mirror URL、--download-threads N、--loader forge|fabric|quilt|neoforge、--loader-version VERSION、--offline、--username NAME、--limit N");
            break;
        case "list":
            foreach (var version in (await workspace.Minecraft.VersionsAsync(ct)).Where(v => operand is null || v.Id.Contains(operand, StringComparison.OrdinalIgnoreCase)).Take(Math.Clamp(limit, 1, 1000))) Console.WriteLine($"{version.Id}\t{version.Type}\t{version.ReleaseTime}");
            break;
        case "java":
            foreach (var runtime in await MinecraftService.DiscoverJavaAsync(ct)) Console.WriteLine($"Java {runtime.Major}\t{runtime.Path}");
            break;
        case "loaders":
            foreach (var version in (await workspace.Minecraft.LoaderVersionsAsync(operand ?? throw new ArgumentException("缺少 Minecraft 版本。"), loader, ct)).Take(Math.Clamp(limit, 1, 1000))) Console.WriteLine(version);
            break;
        case "instances": case "installed":
            foreach (var instance in workspace.Instances.List()) Console.WriteLine($"{instance.Id}\t{instance.Name}\t{instance.VersionId}\t{instance.Isolation}");
            break;
        case "install":
        {
            var version = (await workspace.Minecraft.VersionsAsync(ct)).FirstOrDefault(v => v.Id == operand) ?? throw new ArgumentException("Minecraft 版本不存在。");
            if (loaderVersion is null) Console.WriteLine((await workspace.InstallAsync(version, "Minecraft " + version.Id, loader, progress, ct)).Id);
            else
            {
                await workspace.Minecraft.InstallAsync(version, "原版", progress, ct);
                var id = await workspace.Minecraft.InstallLoaderAsync(version.Id, loader, loaderVersion, progress, ct);
                var instance = new GameInstance { Name = id, VersionId = id, Loader = loader }; workspace.Instances.Save(instance); Console.WriteLine(instance.Id);
            }
            break;
        }
        case "login": case "login-device":
        {
            var session = await workspace.Authentication.LoginMicrosoftDeviceAsync(workspace.Settings.MicrosoftClientId, code => Console.WriteLine($"打开 {code.VerificationUri}，输入设备码 {code.Code}（授权完成后自动继续）"), progress, ct);
            workspace.AddAccount(session.Account); Console.WriteLine("已登录：" + session.Account.Name); break;
        }
        case "inspect":
        {
            var instance = Instance(); var version = workspace.Minecraft.ReadVersion(instance.VersionId);
            Console.WriteLine(JsonSerializer.Serialize(new { instance.Id, instance.Name, instance.VersionId, GameDirectory = workspace.Instances.GameDirectory(instance), MainClass = version["mainClass"]?.GetValue<string>(), Libraries = version["libraries"]?.AsArray().Count }, Storage.Json)); break;
        }
        case "launch":
        {
            using var process = await workspace.LaunchAsync(Instance(), Account(), Console.WriteLine, progress, ct);
            await process.WaitForExitAsync(ct); return process.ExitCode;
        }
        case "backup": Console.WriteLine(await workspace.Instances.BackupAsync(Instance(), ct)); break;
        case "import-pack": Console.WriteLine((await workspace.Content.ImportPackAsync(operand ?? throw new ArgumentException("缺少整合包文件。"), progress, ct)).Id); break;
        case "host":
        {
            await using var room = await workspace.Multiplayer.HostAsync(int.Parse(operand ?? "25565"), progress, ct);
            Console.WriteLine($"房间码 {room.Code}，公网地址 {room.Address}。按 Ctrl+C 关闭。");
            await Task.Delay(Timeout.Infinite, ct); break;
        }
        case "join":
        {
            await using var room = await workspace.Multiplayer.JoinAsync(operand ?? throw new ArgumentException("缺少房间码。"), ct);
            Console.WriteLine($"游戏内连接 {room.Address}。按 Ctrl+C 断开。"); await Task.Delay(Timeout.Infinite, ct); break;
        }
        default: throw new ArgumentException("未知命令：" + command);
    }
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("操作已取消。"); return 130; }
catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }

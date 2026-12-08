using System.Diagnostics;
using System.Text;

namespace NorthStar.Core;

public sealed record ShortcutStartup(string? InstanceId = null, string? GameDirectory = null)
{
    public static ShortcutStartup Parse(IEnumerable<string> arguments)
    {
        string? id = null, root = null;
        using var args = arguments.GetEnumerator();
        while (args.MoveNext())
        {
            var flag = args.Current;
            if (flag is not ("--launch-instance" or "--game-dir")) throw new ArgumentException("未知启动参数：" + flag);
            if (!args.MoveNext() || args.Current.StartsWith("--")) throw new ArgumentException("缺少启动参数值：" + flag);
            if (flag == "--launch-instance")
            {
                if (id is not null) throw new ArgumentException("重复的快捷启动实例参数。");
                id = Storage.Id(args.Current);
            }
            else
            {
                if (root is not null) throw new ArgumentException("重复的快捷启动目录参数。");
                root = GameDirectories.Normalize(args.Current);
            }
        }
        if ((id is null) != (root is null)) throw new ArgumentException("快捷启动必须同时指定实例 ID 和游戏目录。");
        return new(id, root);
    }

    public GameInstance Resolve()
    {
        if (InstanceId is null || GameDirectory is null) throw new InvalidOperationException("没有快捷启动目标。");
        Storage.Id(InstanceId);
        var root = GameDirectories.Normalize(GameDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("快捷方式的游戏目录不存在。");
        return new InstanceStore(root).List().FirstOrDefault(instance => instance.Id == InstanceId)
            ?? throw new InvalidOperationException("快捷方式对应的实例不存在，请重新创建快捷方式。");
    }
}

public static class InstanceShortcuts
{
    public static string Arguments(string root, string id) => string.Join(' ', new[] { "--launch-instance", Storage.Id(id), "--game-dir", GameDirectories.Normalize(root) }.Select(Quote));

    // Windows CommandLineToArgvW escaping, including trailing backslashes before a closing quote.
    private static string Quote(string value)
    {
        var result = new StringBuilder("\""); var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character); slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    public static async Task CreateAsync(string root, string id, string executable, string destination, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("快捷方式仅支持 Windows。");
        new ShortcutStartup(id, root).Resolve();
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("启动器 EXE 路径无效。");
        if (!Path.IsPathFullyQualified(destination) || !destination.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请选择完整的 .lnk 保存路径。");
        destination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destination)!;
        Storage.Child(parent, Path.GetFileName(destination));
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("快捷方式保存目录不存在。");
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("目标已存在，不会覆盖快捷方式。");
        ct.ThrowIfCancellationRequested();
        var temporary = Storage.Child(parent, ".nscl-shortcut-" + Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command", "$ErrorActionPreference='Stop'; $w=New-Object -ComObject WScript.Shell; $s=$w.CreateShortcut($env:NSCL_LINK_DEST); $s.TargetPath=$env:NSCL_LINK_EXE; $s.Arguments=$env:NSCL_LINK_ARGS; $s.WorkingDirectory=[IO.Path]::GetDirectoryName($env:NSCL_LINK_EXE); $s.Description='NorthStar Minecraft Launcher'; $s.Save()" }) start.ArgumentList.Add(argument);
            start.Environment["NSCL_LINK_DEST"] = temporary;
            start.Environment["NSCL_LINK_EXE"] = Path.GetFullPath(executable);
            start.Environment["NSCL_LINK_ARGS"] = Arguments(root, id);
            using var process = Process.Start(start) ?? throw new IOException("无法创建快捷方式。");
            var output = process.StandardOutput.ReadToEndAsync(ct); var error = process.StandardError.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct); await Task.WhenAll(output, error); }
            catch { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); } throw; }
            if (process.ExitCode != 0 || !File.Exists(temporary)) throw new IOException("创建快捷方式失败，请检查保存目录权限。");
            ct.ThrowIfCancellationRequested();
            Storage.Child(parent, Path.GetFileName(destination));
            File.Move(temporary, destination, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

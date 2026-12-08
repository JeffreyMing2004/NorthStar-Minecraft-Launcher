using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using NorthStar.Core;

internal static class ShortcutTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Shortcut regression assertion failed."); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or IOException) { return; }
        throw new Exception("Unsafe shortcut input was accepted.");
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
    private static string[] ParseWindows(string arguments)
    {
        var pointer = CommandLineToArgvW("launcher.exe " + arguments, out var count);
        if (pointer == 0) throw new IOException("Cannot parse Windows arguments.");
        try { return Enumerable.Range(1, count - 1).Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * nint.Size))!).ToArray(); }
        finally { LocalFree(pointer); }
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("shortcut startup binds exact instance and directory and rejects incomplete duplicate and unknown arguments", () =>
        {
            var directory = Path.Combine(root, "shortcut 游戏 ' $literal (space)");
            var store = new InstanceStore(directory);
            store.Save(new GameInstance { Id = "shortcut-test", Name = "Target", VersionId = "1.21.4" });
            var parsed = ShortcutStartup.Parse(["--game-dir", directory, "--launch-instance", "shortcut-test"]);
            Check(parsed.Resolve().Name == "Target");
            Check(ShortcutStartup.Parse([]).InstanceId is null);
            foreach (var args in new[] { new[] { "--launch-instance" }, new[] { "--game-dir", directory }, new[] { "--launch-instance", "../escape", "--game-dir", directory }, new[] { "--launch-instance", "a", "--launch-instance", "b" }, new[] { "--game-dir", directory, "--game-dir", directory }, new[] { "--other" }, new[] { "--game-dir", "relative", "--launch-instance", "a" } }) Reject(() => ShortcutStartup.Parse(args));
            Reject(() => new ShortcutStartup("missing", directory).Resolve());
            var missing = Path.Combine(root, "shortcut-missing-root");
            Reject(() => new ShortcutStartup("shortcut-test", missing).Resolve()); Check(!Directory.Exists(missing));
            if (OperatingSystem.IsWindows())
            {
                Check(ShortcutStartup.Parse(ParseWindows(InstanceShortcuts.Arguments(directory, "shortcut-test"))) == parsed);
                var drive = Path.GetPathRoot(directory)!;
                Check(ParseWindows(InstanceShortcuts.Arguments(drive, "shortcut-test"))[3] == GameDirectories.Normalize(drive));
            }
            return Task.CompletedTask;
        });
        test("Windows shortcut round trips target arguments and working directory without shell interpolation or overwrites", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var directory = Path.Combine(root, "shortcut 游戏 ' $literal (space)");
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var destination = Path.Combine(directory, "游戏 ' $shortcut.lnk");
            await InstanceShortcuts.CreateAsync(directory, "shortcut-test", exe, destination);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:NSCL_TEST_LINK); @{target=$s.TargetPath;arguments=$s.Arguments;working=$s.WorkingDirectory}|ConvertTo-Json -Compress" }) start.ArgumentList.Add(arg);
            start.Environment["NSCL_TEST_LINK"] = destination;
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync();
            Check(process.ExitCode == 0);
            using var document = JsonDocument.Parse(output);
            Check(string.Equals(document.RootElement.GetProperty("target").GetString(), exe, StringComparison.OrdinalIgnoreCase));
            Check(string.Equals(document.RootElement.GetProperty("working").GetString(), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase));
            Check(ShortcutStartup.Parse(ParseWindows(document.RootElement.GetProperty("arguments").GetString()!)).Resolve().Id == "shortcut-test");
            var original = File.ReadAllBytes(destination);
            try { await InstanceShortcuts.CreateAsync(directory, "shortcut-test", exe, destination); throw new Exception("Overwrote shortcut"); } catch (IOException) { }
            Check(File.ReadAllBytes(destination).SequenceEqual(original));
            var cancelled = Path.Combine(directory, "cancelled.lnk");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            try { await InstanceShortcuts.CreateAsync(directory, "shortcut-test", exe, cancelled, cancellation.Token); throw new Exception("Ignored cancellation"); } catch (OperationCanceledException) { }
            Check(!File.Exists(cancelled) && !Directory.EnumerateFiles(directory, ".nscl-shortcut-*").Any());
            var missingTarget = Path.Combine(directory, "missing.lnk");
            try { await InstanceShortcuts.CreateAsync(directory, "missing", exe, missingTarget); throw new Exception("Created missing target shortcut"); } catch (InvalidOperationException) { }
            Check(!File.Exists(missingTarget));
        });
    }
}

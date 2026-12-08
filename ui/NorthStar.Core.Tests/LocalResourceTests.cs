using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class LocalResourceTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Local resource assertion failed."); }
    private static async Task Reject(Func<Task> action)
    { try { await action(); } catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException) { return; } throw new Exception("Expected resource operation rejection."); }
    private static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    private sealed class Fixture : IDisposable
    {
        public LauncherWorkspace Workspace; public GameInstance Instance = new() { Id = "resource-fixture", Name = "Resources", VersionId = "1.21.4" };
        public LocalResourceService Service; public string Game;
        public Fixture(string path)
        {
            Directory.CreateDirectory(path); Storage.Write(Path.Combine(path, "settings.json"), new LauncherSettings { GameDirectory = Path.Combine(path, "games") });
            Workspace = new(path); Workspace.Instances.Save(Instance); Game = Workspace.Instances.GameDirectory(Instance); Service = new(Workspace);
        }
        public void Dispose() => Workspace.Dispose();
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("local resources list ZIP folders missing records and both disabled kinds without enumerating private data", () =>
        {
            using var f = new Fixture(Path.Combine(root, "resources-list"));
            Write(Path.Combine(f.Game, "resourcepacks/a.zip"), "a"); Write(Path.Combine(f.Game, "resourcepacks/readme.txt"), "ignored");
            Directory.CreateDirectory(Path.Combine(f.Game, "resourcepacks/Empty")); Write(Path.Combine(f.Game, ".nscl/disabled/resourcepacks/Folder/pack.mcmeta"), "{}"); Write(Path.Combine(f.Game, ".nscl/disabled/shaderpacks/s.zip"), "shader");
            Write(Path.Combine(f.Game, ".nscl-content.json"), """{"resources":{"missing":{"kind":"ResourcePack","file":{"path":"resourcepacks/missing.zip"},"version":{"name":"Missing"}}}}""");
            var list = f.Service.List(f.Instance, LocalResourceKind.ResourcePack);
            Check(list.Count == 4 && list.Single(e => e.Name == "Empty").IsDirectory && list.Single(e => e.Name == "Missing").Missing && !list.Single(e => e.Name == "Folder").Enabled);
            Check(f.Service.List(f.Instance, LocalResourceKind.Shader).Single().RelativePath == ".nscl/disabled/shaderpacks/s.zip"); return Task.CompletedTask;
        });
        test("resource changes preserve unknown registry fields pack receipts folder contents and create recoverable full backups", async () =>
        {
            using var f = new Fixture(Path.Combine(root, "resources-managed")); Write(Path.Combine(f.Game, "resourcepacks/Folder/pack.mcmeta"), "pack"); Directory.CreateDirectory(Path.Combine(f.Game, "resourcepacks/Folder/Empty"));
            Write(Path.Combine(f.Game, ".nscl-content.json"), """{"future":7,"mods":{},"resources":{"p":{"kind":"ResourcePack","file":{"path":"resourcepacks/Folder"},"future":true,"version":{"name":"Managed","project_id":"p"}}},"pack":{"files":[{"path":"resourcepacks/Folder/pack.mcmeta","future":9}]}}""");
            Write(Path.Combine(f.Game, ".nscl-pack.json"), """{"name":"Pack","version":"1","files":{"resourcepacks/Folder/pack.mcmeta":"hash"},"future":4}""");
            async Task Change(LocalResourceAction action)
            {
                var entry = f.Service.List(f.Instance, LocalResourceKind.ResourcePack).Single(); Check(entry.PackOwned && entry.ProjectId == "p");
                var plan = await f.Service.PlanAsync(f.Instance, LocalResourceKind.ResourcePack, entry, action); await f.Service.ApplyAsync(plan);
                Check(File.ReadAllText(Path.Combine(f.Game, plan.Target, "pack.mcmeta")) == "pack" && Directory.Exists(Path.Combine(f.Game, plan.Target, "Empty")));
            }
            await Change(LocalResourceAction.Disable);
            var record = JsonNode.Parse(File.ReadAllText(Path.Combine(f.Game, ".nscl-content.json")))!;
            Check(record["future"]!.GetValue<int>() == 7 && record["resources"]!["p"]!["future"]!.GetValue<bool>() && record["resources"]!["p"]!["file"]!["path"]!.GetValue<string>() == ".nscl/disabled/resourcepacks/Folder");
            Check(f.Workspace.Instances.Snapshots(f.Instance).Single().DisabledContent);
            await Change(LocalResourceAction.Enable); await Change(LocalResourceAction.Recycle);
            Check(f.Service.List(f.Instance, LocalResourceKind.ResourcePack).Count == 0);
            var receipt = JsonNode.Parse(File.ReadAllText(Path.Combine(f.Game, ".nscl-pack.json")))!; Check(receipt["files"]!.AsObject().Count == 0 && receipt["future"]!.GetValue<int>() == 4);
            var original = f.Workspace.Instances.Snapshots(f.Instance).Last(); await f.Workspace.Instances.RestoreAsync(f.Instance, original.Path);
            Check(f.Service.List(f.Instance, LocalResourceKind.ResourcePack).Single().Enabled);
        });
        test("resource previews reject stale contents records metadata roots collisions and cancellation", async () =>
        {
            foreach (var mode in new[] { "content", "record", "receipt", "instance", "root", "collision", "cancel" })
            {
                using var f = new Fixture(Path.Combine(root, "resources-stale-" + mode)); var path = Path.Combine(f.Game, "shaderpacks/s.zip"); Write(path, "old");
                var plan = await f.Service.PlanAsync(f.Instance, LocalResourceKind.Shader, f.Service.List(f.Instance, LocalResourceKind.Shader).Single(), LocalResourceAction.Disable);
                if (mode == "content") { var stamp = File.GetLastWriteTimeUtc(path); File.WriteAllText(path, "new"); File.SetLastWriteTimeUtc(path, stamp); }
                if (mode == "record") Write(Path.Combine(f.Game, ".nscl-content.json"), "{}");
                if (mode == "receipt") Write(Path.Combine(f.Game, ".nscl-pack.json"), "{}");
                if (mode == "instance") { f.Instance.Name = "Changed"; f.Workspace.Instances.Save(f.Instance); }
                if (mode == "root") f.Workspace.Settings.GameDirectory = Path.Combine(root, "other-resources");
                if (mode == "collision") Write(Path.Combine(f.Game, plan.Target), "keep");
                using var ct = new CancellationTokenSource(); if (mode == "cancel") ct.Cancel();
                await Reject(() => f.Service.ApplyAsync(plan, ct: ct.Token)); Check(File.Exists(path) && f.Workspace.Instances.Backups(f.Instance).Count == 0);
            }
        });
        test("resource move rolls back files and raw registry if receipt publication fails or cancellation follows move", async () =>
        {
            foreach (var cancel in new[] { false, true })
            {
                using var f = new Fixture(Path.Combine(root, "resources-rollback-" + cancel)); Write(Path.Combine(f.Game, "shaderpacks/s.zip"), "shader");
                const string registry = """{"resources":{"s":{"kind":"Shader","file":{"path":"shaderpacks/s.zip"}}}}""";
                Write(Path.Combine(f.Game, ".nscl-content.json"), registry); Write(Path.Combine(f.Game, ".nscl-pack.json"), """{"files":{"shaderpacks/s.zip":"hash"}}""");
                var plan = await f.Service.PlanAsync(f.Instance, LocalResourceKind.Shader, f.Service.List(f.Instance, LocalResourceKind.Shader).Single(), LocalResourceAction.Disable);
                using var ct = new CancellationTokenSource(); var receipt = Path.Combine(f.Game, ".nscl-pack.json");
                var progress = new InlineProgress(() => { if (cancel) ct.Cancel(); else { File.Delete(receipt); Directory.CreateDirectory(receipt); } });
                await Reject(() => f.Service.ApplyAsync(plan, progress, ct.Token));
                Check(File.ReadAllText(Path.Combine(f.Game, "shaderpacks/s.zip")) == "shader" && !File.Exists(Path.Combine(f.Game, plan.Target)) && File.ReadAllText(Path.Combine(f.Game, ".nscl-content.json")) == registry && f.Workspace.Instances.Backups(f.Instance).Count == 1);
            }
        });
        test("resource management rejects unsafe registry paths and nested junctions", async () =>
        {
            using var f = new Fixture(Path.Combine(root, "resources-unsafe")); Write(Path.Combine(f.Game, ".nscl-content.json"), """{"resources":{"x":{"kind":"Shader","file":{"path":"../outside.zip"}}}}""");
            await Reject(() => Task.FromResult(f.Service.List(f.Instance, LocalResourceKind.Shader))); File.Delete(Path.Combine(f.Game, ".nscl-content.json"));
            var outside = Path.Combine(root, "resources-link-outside"); Directory.CreateDirectory(outside); Write(Path.Combine(outside, "keep.txt"), "keep");
            var link = Path.Combine(f.Game, "resourcepacks/Folder/link"); Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!.WaitForExit();
            try { Check(Directory.Exists(link)); await Reject(() => Task.FromResult(f.Service.List(f.Instance, LocalResourceKind.ResourcePack))); Check(File.ReadAllText(Path.Combine(outside, "keep.txt")) == "keep"); }
            finally { Directory.Delete(link); }
        });
    }
    private sealed class InlineProgress(Action action) : IProgress<DownloadProgress> { public void Report(DownloadProgress value) => action(); }
}

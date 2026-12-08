using System.Diagnostics;
using NorthStar.Core;

internal static class InstanceDeletionTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Instance deletion assertion failed."); }
    private static void Reject<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static GameInstance Create(InstanceStore store, string id, string isolation = "isolated")
    {
        var instance = new GameInstance { Id = id, Name = id, VersionId = "1.21.4", Isolation = isolation };
        store.Save(instance);
        var content = Path.Combine(store.GameDirectory(instance), "saves", "world"); Directory.CreateDirectory(content);
        File.WriteAllText(Path.Combine(content, "level.dat"), "world");
        Storage.Write(Path.Combine(store.Root, "versions", "1.21.4", "1.21.4.json"), new { id = "1.21.4", libraries = Array.Empty<object>() });
        return instance;
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("permanent deletion removes only owned isolated data and preserves runtime neighbours and backups", async () =>
        {
            var store = new InstanceStore(Path.Combine(root, "delete-isolated"));
            var instance = Create(store, "delete-one"); var neighbour = Create(store, "keep-two");
            var backup = await store.BackupAsync(instance);
            var plan = store.PlanDeletion(instance);
            Check(plan.FileCount >= 2 && plan.Bytes > 0 && !plan.Synthetic);
            store.Delete(plan);
            Check(!Directory.Exists(store.GameDirectory(instance)) && File.Exists(backup));
            Check(File.Exists(Path.Combine(store.GameDirectory(neighbour), "saves/world/level.dat")) && File.Exists(Path.Combine(store.Root, "versions/1.21.4/1.21.4.json")));
            Check(store.List().All(item => item.Id != instance.Id));
        });
        test("deleting shared version and external entries preserves game data and hides synthesized entries across refresh", () =>
        {
            var store = new InstanceStore(Path.Combine(root, "delete-shared"));
            foreach (var isolation in new[] { "shared", "version" })
            {
                var instance = Create(store, "delete-" + isolation, isolation);
                store.Delete(store.PlanDeletion(instance));
                Check(File.Exists(Path.Combine(store.GameDirectory(instance), "saves/world/level.dat")) && !File.Exists(store.Metadata(instance)));
            }
            var external = store.List().Single(); Check(external.Id == "external-1.21.4");
            var plan = store.PlanDeletion(external); Check(plan.Synthetic && plan.FileCount == 0);
            store.Delete(plan);
            Check(new InstanceStore(store.Root).List().Count == 0 && File.Exists(Path.Combine(store.Root, "versions/1.21.4/1.21.4.json")));
            var replacement = Create(store, "replacement"); Check(store.List().Single().Id == replacement.Id);
            return Task.CompletedTask;
        });
        test("deletion rejects stale metadata changed tree cancellation foreign roots and invalid archive paths before removing files", () =>
        {
            var store = new InstanceStore(Path.Combine(root, "delete-stale")); var instance = Create(store, "stale");
            var plan = store.PlanDeletion(instance);
            Reject<InvalidOperationException>(() => new InstanceStore(Path.Combine(root, "delete-other")).Delete(plan));
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            Reject<OperationCanceledException>(() => store.Delete(plan, cancel.Token));
            File.WriteAllText(Path.Combine(store.GameDirectory(instance), "new.txt"), "new");
            Reject<InvalidOperationException>(() => store.Delete(plan));
            plan = store.PlanDeletion(instance); instance.Name = "Changed"; store.Save(instance);
            Reject<InvalidOperationException>(() => store.Delete(plan));
            Reject<InvalidOperationException>(() => store.PlanDeletion(new GameInstance { Id = instance.Id, Name = "old", VersionId = instance.VersionId }));
            Check(File.Exists(Path.Combine(store.GameDirectory(instance), "saves/world/level.dat")));
            Reject<InvalidDataException>(() => store.PlanArchivedDeletion(new("../versions", instance)));
            Reject<InvalidDataException>(() => store.PlanArchivedDeletion(new("entry", instance) { ArchiveRoot = "versions" }));
            return Task.CompletedTask;
        });
        test("recycle cleanup deletes selected CSharp and Rust archives while preserving active instances shared files and siblings", () =>
        {
            var store = new InstanceStore(Path.Combine(root, "delete-archives"));
            var first = Create(store, "archive-one"); var second = Create(store, "archive-two");
            store.Archive(first); store.Archive(second);
            var selected = store.Archived().First(item => item.Instance.Id == first.Id);
            var plan = store.PlanArchivedDeletion(selected);
            selected.Instance.Name = "Stale";
            Reject<InvalidOperationException>(() => store.PlanArchivedDeletion(selected));
            var active = Create(store, first.Id); // An archive's ID may now be reused by a live instance.
            store.Delete(plan);
            Check(store.Archived().Count == 1 && File.Exists(store.Metadata(active)));
            var legacyPath = Path.Combine(store.Root, "archived-instances", "rust-entry"); Directory.CreateDirectory(legacyPath);
            var legacy = new GameInstance { Id = "rust-shared", Name = "Rust shared", VersionId = "1.21.4", Isolation = "shared" };
            Storage.Write(Path.Combine(legacyPath, "nscl-instance.json"), legacy);
            Directory.CreateDirectory(Path.Combine(store.Root, "saves")); File.WriteAllText(Path.Combine(store.Root, "saves/keep.dat"), "keep");
            store.Delete(store.PlanArchivedDeletion(store.Archived().Single(item => item.ArchiveRoot == "archived-instances")));
            Check(!Directory.Exists(legacyPath) && File.Exists(Path.Combine(store.Root, "saves/keep.dat")) && store.Archived().Count == 1);
            return Task.CompletedTask;
        });
        test("permanent deletion rejects nested junctions including empty directories before deleting any content", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var store = new InstanceStore(Path.Combine(root, "delete-junction")); var instance = Create(store, "linked");
            var outside = Path.Combine(root, "delete-outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
            var plan = store.PlanDeletion(instance);
            var link = Path.Combine(store.GameDirectory(instance), "linked-world");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:NSCL_DELETE_LINK -Value $env:NSCL_DELETE_TARGET | Out-Null" }) start.ArgumentList.Add(arg);
            start.Environment["NSCL_DELETE_LINK"] = link; start.Environment["NSCL_DELETE_TARGET"] = outside;
            using var process = Process.Start(start)!; await process.WaitForExitAsync(); Check(process.ExitCode == 0);
            try
            {
                Reject<IOException>(() => store.PlanDeletion(instance)); Reject<IOException>(() => store.Delete(plan));
                Check(File.ReadAllText(Path.Combine(outside, "keep.txt")) == "keep" && File.Exists(store.Metadata(instance)) && File.Exists(Path.Combine(store.GameDirectory(instance), "saves/world/level.dat")));
            }
            finally { Directory.Delete(link); } // Remove the junction itself, never recursively traverse its target.
        });
    }
}

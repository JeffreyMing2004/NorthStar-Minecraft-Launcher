using NorthStar.Core;

internal static class AppearancePreferenceTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Appearance preference assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("banner and navigation preferences round trip and missing local images remain valid fallbacks", () =>
        {
            var config = Path.Combine(root, "appearance-preferences");
            using (var workspace = new LauncherWorkspace(config, new DenyVault()))
            {
                workspace.Settings.GameDirectory = Path.Combine(root, "appearance-preferences-game");
                workspace.Settings.Appearance = new() { BannerStyle = "Image", ImagePath = Path.Combine(root, "missing-banner.png"), Color = "#123456", Accent = "#fedcba", UseAccent = true };
                workspace.Settings.HideMultiplayer = true; workspace.Save();
            }
            using var loaded = new LauncherWorkspace(config, new DenyVault());
            Check(loaded.Settings.Appearance.BannerStyle == "Image" && loaded.Settings.Appearance.Color == "#123456" && loaded.Settings.Appearance.UseAccent && loaded.Settings.HideMultiplayer);
            Check(!File.Exists(loaded.Settings.Appearance.ImagePath));
            return Task.CompletedTask;
        });
        test("invalid appearance colors remote images and styles fail before preferences are written", async () =>
        {
            using var workspace = new LauncherWorkspace(Path.Combine(root, "invalid-appearance-config"), new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "invalid-appearance-game"); workspace.Save();
            var path = Path.Combine(workspace.DataDirectory, "settings.json"); var before = File.ReadAllText(path);
            foreach (var appearance in new[] { new AppearanceSettings { Color = "#123" }, new AppearanceSettings { Accent = "private-value" }, new AppearanceSettings { ImagePath = "https://example.invalid/image.png" }, new AppearanceSettings { ImagePath = "relative.png" }, new AppearanceSettings { BannerStyle = "Unknown" } })
            {
                workspace.Settings.Appearance = appearance;
                await Reject<ArgumentException>(() => { workspace.Save(); return Task.CompletedTask; });
                Check(File.ReadAllText(path) == before);
            }
        });
        test("Rust banner colors theme reduced motion and hidden multiplayer import with validation", async () =>
        {
            var source = Path.Combine(root, "legacy-appearance-preferences");
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { game_directory = Path.Combine(root, "legacy-appearance-pref-game"), hide_multiplayer = true, appearance = new { theme = "Light", reduced_motion = true, banner = new { style = "Solid", image = "", color = new[] { 12, 34, 56 }, accent = new[] { 255, 128, 0 }, use_accent = true } } });
            using var workspace = new LauncherWorkspace(Path.Combine(root, "legacy-appearance-pref-config"), new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "legacy-appearance-pref-current"); workspace.Save(); LegacyImport.Import(workspace, source);
            Check(workspace.Settings.Appearance.Color == "#0C2238" && workspace.Settings.Appearance.Accent == "#FF8000" && workspace.Settings.Appearance.UseAccent && workspace.Settings.Theme == "Light" && workspace.Settings.ReducedMotion && workspace.Settings.HideMultiplayer);
            var before = File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json"));
            Storage.Write(Path.Combine(source, "nscl-settings.json"), new { appearance = new { banner = new { color = new[] { 1, 2 } } } });
            await Reject<InvalidDataException>(() => { LegacyImport.Import(workspace, source); return Task.CompletedTask; });
            Check(File.ReadAllText(Path.Combine(workspace.DataDirectory, "settings.json")) == before);
        });
    }
}

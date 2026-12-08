using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public static class LegacyImport
{
    public static void Import(LauncherWorkspace workspace, string directory)
    {
        directory = Path.GetFullPath(directory);
        var settingsPath = Path.Combine(Path.GetFullPath(directory), "nscl-settings.json");
        if (!File.Exists(settingsPath) && Directory.Exists(Path.Combine(directory, "NSCL"))) { directory = Path.Combine(directory, "NSCL"); settingsPath = Path.Combine(directory, "nscl-settings.json"); }
        if (!File.Exists(settingsPath)) throw new FileNotFoundException("未找到旧版 nscl-settings.json。");
        var legacy = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        var accountsPath = Path.Combine(directory, "nscl-accounts.json");
        var legacyAccounts = File.Exists(accountsPath) ? JsonNode.Parse(File.ReadAllText(accountsPath))!.AsObject() : new JsonObject();
        // Validate all legacy appearance files before changing settings, accounts or caches.
        var appearanceFiles = LegacyAppearanceImport.Prepare(directory, workspace.DataDirectory, legacyAccounts["accounts"]?.AsArray() ?? []);
        // Resolve the Rust directory catalog before mutating the current workspace.
        var importedGame = legacy["game_directory"]?.GetValue<string>();
        var importedDirectories = (legacy["game_directories"]?.AsArray() ?? []).Select(item => GameDirectories.Normalize(item!.GetValue<string>())).ToList();
        if (!string.IsNullOrWhiteSpace(importedGame)) importedGame = GameDirectories.Normalize(importedGame);
        else importedGame = workspace.Settings.GameDirectory;
        importedDirectories.Add(importedGame);
        importedDirectories = GameDirectories.List(workspace.Settings).Concat(importedDirectories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var importedIsolation = legacy["default_isolation"]?.GetValue<string>() ?? workspace.Settings.DefaultIsolation;
        var importedLaunch = legacy["launch"]?.Deserialize<LaunchOptions>(Storage.Json) ?? workspace.Settings.Launch;
        var importedPolicy = legacy["backup_policy"];
        var policy = new BackupPolicy { KeepCount = importedPolicy?["keep_count"]?.GetValue<int>() ?? workspace.Settings.BackupPolicy.KeepCount, MaxMiB = importedPolicy?["max_mib"]?.GetValue<long>() ?? workspace.Settings.BackupPolicy.MaxMiB };
        var oldAppearance = legacy["appearance"];
        var banner = oldAppearance?["banner"];
        string Color(string key, string fallback)
        {
            if (banner?[key] is not JsonArray array) return fallback;
            if (array.Count != 3) throw new InvalidDataException("旧横幅颜色无效。");
            return "#" + string.Concat(array.Select(value => value!.GetValue<byte>().ToString("X2")));
        }
        var appearance = banner is null ? workspace.Settings.Appearance : new AppearanceSettings
        {
            BannerStyle = banner["style"]?.GetValue<string>() ?? "Builtin", ImagePath = banner["image"]?.GetValue<string>() ?? "",
            Color = Color("color", "#1D3A30"), Accent = Color("accent", "#B1EDC7"), UseAccent = banner["use_accent"]?.GetValue<bool>() ?? false
        };
        appearance.Validate();
        var backupDirectory = legacy["backup_directory"]?.GetValue<string>() ?? workspace.Settings.BackupDirectory;
        if (importedIsolation is not ("isolated" or "shared")) throw new InvalidDataException("旧默认隔离设置无效。");
        importedLaunch.Validate(); policy.Validate();
        if (!string.IsNullOrWhiteSpace(backupDirectory))
        {
            if (!Path.IsPathFullyQualified(backupDirectory)) throw new InvalidDataException("旧备份目录必须为绝对路径。");
            Storage.Child(backupDirectory, "backup-path-check");
        }
        var backup = Path.Combine(workspace.DataDirectory, "migration-backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        foreach (var name in new[] { "settings.json", "accounts.json" }) if (File.Exists(Path.Combine(workspace.DataDirectory, name))) File.Copy(Path.Combine(workspace.DataDirectory, name), Path.Combine(backup, name));
        var settings = workspace.Settings;
        settings.GameDirectory = importedGame;
        settings.GameDirectories = importedDirectories;
        settings.Appearance = appearance;
        settings.HideMultiplayer = legacy["hide_multiplayer"]?.GetValue<bool>() ?? settings.HideMultiplayer;
        settings.Theme = oldAppearance?["theme"]?.GetValue<string>() switch { "Dark" => "Dark", "Light" => "Light", "HighContrast" => "Default", _ => settings.Theme };
        settings.ReducedMotion = oldAppearance?["reduced_motion"]?.GetValue<bool>() ?? settings.ReducedMotion;
        settings.DefaultIsolation = importedIsolation; settings.Launch = importedLaunch; settings.BackupPolicy = policy; settings.BackupDirectory = backupDirectory;
        settings.AutomaticBackup = importedPolicy?["enabled"]?.GetValue<bool>() ?? settings.AutomaticBackup;
        settings.JavaPath = legacy["java_path"]?.GetValue<string>() ?? settings.JavaPath;
        settings.AutoJava = legacy["auto_java"]?.GetValue<bool>() ?? true;
        settings.AutoMemory = legacy["auto_memory"]?.GetValue<bool>() ?? true;
        settings.MemoryGiB = Math.Clamp((legacy["memory"]?.GetValue<uint>() ?? 4096) / 1024d, 1, 32);
        settings.DownloadThreads = Math.Clamp(legacy["source"]?["parallel_downloads"]?.GetValue<int>() ?? 8, 1, 16);
        settings.SourceIndex = legacy["source"]?["kind"]?.GetValue<string>() switch { "Official" => 1, "Custom" => 2, _ => 0 };
        settings.CustomSource = legacy["source"]?["custom_base"]?.GetValue<string>() ?? "";
        settings.MicrosoftClientId = legacy["microsoft_client_id"]?.GetValue<string>() ?? settings.MicrosoftClientId;
        settings.SelectedInstance = legacy["selected_instance"]?.GetValue<string>();
        settings.LittleSkinSkins = legacy["littleskin_skins"]?.GetValue<bool>() ?? true;
        if (File.Exists(accountsPath))
        {
            var accounts = legacyAccounts;
            foreach (var item in accounts["accounts"]?.AsArray() ?? [])
            {
                var kind = item!["kind"]?.GetValue<string>() ?? "microsoft";
                var account = new PlayerAccount { Id = item["id"]!.GetValue<string>(), Name = item["name"]!.GetValue<string>(), Kind = kind, ClientId = item["client_id"]?.GetValue<string>() ?? "", Xuid = item["xuid"]?.GetValue<string>() ?? "", ProfileId = item["external"]?["profile"]?.GetValue<string>(), Server = item["external"]?["root"]?.GetValue<string>(), Login = item["external"]?["login"]?.GetValue<string>() };
                Storage.Id(account.Id);
                if (kind == "offline" && account.Id != Storage.OfflineUuid(account.Name)) throw new InvalidDataException("旧离线账号 UUID 与玩家名不匹配。");
                if (!workspace.Accounts.Any(a => a.Id == account.Id)) workspace.Accounts.Add(account);
            }
            settings.SelectedAccount = accounts["selected"]?.GetValue<string>();
        }
        using var appearanceTransaction = new LegacyAppearanceImport.Transaction();
        appearanceTransaction.Write(appearanceFiles);
        workspace.Save();
        appearanceTransaction.Complete();
    }
}

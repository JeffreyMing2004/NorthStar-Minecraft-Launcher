using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NorthStar.Core;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.Views;
using Windows.Graphics.Imaging;

namespace NorthStar.WinUI.Diagnostics;

internal static class UiVerification
{
    public static async Task RunAsync(MainWindow window, string outputDirectory)
    {
        var results = new List<object>();
        var originalSize = window.AppWindow.Size;
        Directory.CreateDirectory(outputDirectory);
        void Check(string name, bool passed)
        {
            results.Add(new { name, passed });
            if (!passed) throw new InvalidOperationException("UI verification failed: " + name);
        }
        try
        {
            Check("isolated verification workspace", App.Workspace.IsVerification && App.Workspace.Core.DataDirectory != Storage.DefaultDataDirectory);
            Check("fresh installation has no fabricated accounts or instances", App.Workspace.Accounts.Count == 0 && App.Workspace.Instances.Count == 0);
            App.Workspace.Settings.ReducedMotion = true;
            await Task.Delay(500);
            foreach (var theme in new[] { "Dark", "Light" })
            {
                window.ApplyTheme(theme);
                foreach (var route in new[] { "home", "instances", "accounts", "downloads", "tasks", "multiplayer", "settings", "about" })
                {
                    window.Navigate(route); await Task.Delay(200);
                    Check($"{theme}/{route} empty page loads", window.PageFrame.Content is Page { ActualWidth: > 0, ActualHeight: > 0 });
                    await CaptureAsync(window.LayoutRoot, outputDirectory, $"{theme.ToLowerInvariant()}-{route}.png");
                }
            }
            var initialGameDirectory = App.Workspace.Settings.GameDirectory;
            var shortcutRoot = Path.Combine(App.Workspace.Core.DataDirectory, "shortcut game directory");
            new InstanceStore(shortcutRoot).Save(new GameInstance { Id = "shortcut-verification", Name = "快捷启动目标", VersionId = "1.21.4" });
            var shortcutLaunch = App.Workspace.LaunchShortcutAsync(new("shortcut-verification", shortcutRoot));
            var identityDialog = await WaitForDialogAsync(shortcutLaunch);
            Check("shortcut selects exact directory and instance before asking for missing identity", GameDirectories.Same(App.Workspace.Settings.GameDirectory, shortcutRoot) && App.Workspace.SelectedInstance?.Id == "shortcut-verification" && identityDialog.Title as string == "需要游戏身份");
            identityDialog.Hide(); await shortcutLaunch;
            Check("shortcut never fabricates an offline identity or launches without an account", App.Workspace.Accounts.Count == 0 && App.Workspace.Tasks.Count == 0);
            Directory.CreateDirectory(initialGameDirectory);
            var missingShortcutRejected = false;
            try { await App.Workspace.LaunchShortcutAsync(new("missing-target", initialGameDirectory)); } catch (InvalidOperationException) { missingShortcutRejected = true; }
            Check("missing shortcut target preserves active directory and selection", missingShortcutRejected && GameDirectories.Same(App.Workspace.Settings.GameDirectory, shortcutRoot) && App.Workspace.SelectedInstance?.Id == "shortcut-verification");
            App.Workspace.SwitchGameDirectory(initialGameDirectory);
            App.Workspace.Core.ForgetGameDirectory(shortcutRoot);
            App.Workspace.AddOffline("VerifyPlayer");
            App.Workspace.Core.Instances.Save(new GameInstance { Id = "verification-vanilla", Name = "验证原版实例", VersionId = "1.21.4", Pinned = true });
            App.Workspace.Core.Instances.Save(new GameInstance { Id = "verification-fabric", Name = "验证 Fabric 实例", VersionId = "fabric-loader-0.16.10-1.21.4", Loader = "Fabric", Group = "整合包" });
            App.Workspace.Reload();
            Check("offline identity persists", App.Workspace.SelectedAccount?.Source?.Id == Storage.OfflineUuid("VerifyPlayer"));
            using (var reloaded = new LauncherWorkspace(App.Workspace.Core.DataDirectory)) Check("workspace survives reload", reloaded.Accounts.Count == 1 && reloaded.Instances.List().Count == 2);
            var recycle = new GameInstance { Id = "verification-recycle", Name = "验证回收实例", VersionId = "1.21.4" };
            App.Workspace.Core.Instances.Save(recycle);
            App.Workspace.Core.Instances.Archive(recycle);
            window.Navigate("instances"); await Task.Delay(150);
            var recoveryTask = ((InstancesPage)window.PageFrame.Content).ShowRestoreArchivedDialogAsync();
            var recoveryDialog = await WaitForDialogAsync(recoveryTask);
            var recoveryPicker = ((StackPanel)recoveryDialog.Content).Children.OfType<ComboBox>().Single();
            Check("recovery dialog lists recycled instance metadata", recoveryPicker.Items.Count == 1 && recoveryPicker.SelectedItem.ToString()!.Contains("验证回收实例"));
            recoveryDialog.Hide(); await recoveryTask;
            Check("cancelling recovery retains recycled files", App.Workspace.Core.Instances.Archived().Count == 1);
            var cleanupTask = ((InstancesPage)window.PageFrame.Content).ShowDeletionDialogAsync(archived: true);
            var cleanupDialog = await WaitForDialogAsync(cleanupTask);
            Check("recycle cleanup lists exact archive scope", ((StackPanel)cleanupDialog.Content).Children.OfType<ComboBox>().Single().Items[0].ToString()!.Contains("trash/archive-"));
            cleanupDialog.Hide(); await cleanupTask;
            Check("cancelling recycle cleanup preserves archive", App.Workspace.Core.Instances.Archived().Count == 1);
            App.Workspace.Core.Instances.RestoreArchived(App.Workspace.Core.Instances.Archived().Single().Entry);
            App.Workspace.Reload();
            Check("recovered instance returns to workspace", App.Workspace.Instances.Any(item => item.Id == recycle.Id));
            var deletionPage = (InstancesPage)window.PageFrame.Content;
            var deletionSource = App.Workspace.SelectedInstance!.Source!;
            var deletionMetadata = App.Workspace.Core.Instances.Metadata(deletionSource);
            var deletionTask = deletionPage.ShowDeletionDialogAsync();
            var deletionDialog = await WaitForDialogAsync(deletionTask);
            var deletionPanel = (StackPanel)deletionDialog.Content;
            var deletionName = deletionPanel.Children.OfType<TextBox>().Single();
            Check("permanent deletion shows exact owned directory and starts disabled", !deletionDialog.IsPrimaryButtonEnabled && deletionPanel.Children.OfType<TextBlock>().Any(text => text.Text.Contains(Path.GetDirectoryName(deletionMetadata)!)));
            deletionName.Text = "wrong name";
            await Task.Delay(80);
            Check("permanent deletion rejects wrong confirmation name", !deletionDialog.IsPrimaryButtonEnabled);
            deletionName.Text = deletionSource.Name;
            await Task.Delay(80);
            Check("permanent deletion requires exact confirmation name", deletionDialog.IsPrimaryButtonEnabled);
            await CaptureAsync(deletionDialog, outputDirectory, "permanent-deletion-dialog.png");
            deletionDialog.Hide(); await deletionTask;
            Check("cancelling permanent deletion preserves metadata and creates no task", File.Exists(deletionMetadata) && App.Workspace.Tasks.Count == 0);
            var resourceGame = App.Workspace.Core.Instances.GameDirectory(deletionSource);
            var resourceFile = Path.Combine(resourceGame, "resourcepacks/ui-pack.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(resourceFile)!); File.WriteAllText(resourceFile, "ui-resource");
            var shaderFile = Path.Combine(resourceGame, ".nscl/disabled/shaderpacks/ui-shader.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(shaderFile)!); File.WriteAllText(shaderFile, "ui-shader");
            var resourcesTask = deletionPage.ShowResourcesAsync(); var resourcesDialog = await WaitForDialogAsync(resourcesTask);
            var resourcePickers = ((StackPanel)resourcesDialog.Content).Children.OfType<ComboBox>().ToArray();
            Check("resource management shows local ZIP state path and default disable action", resourcesDialog.IsPrimaryButtonEnabled && resourcePickers[1].Items[0].ToString()!.Contains("resourcepacks/ui-pack.zip") && resourcePickers[2].SelectedIndex == 1);
            resourcePickers[0].SelectedIndex = 1; await Task.Delay(80);
            Check("shader selection shows disabled resources and defaults to enable", resourcePickers[1].Items[0].ToString()!.Contains("禁用") && resourcePickers[1].Items[0].ToString()!.Contains(".nscl/disabled/shaderpacks/ui-shader.zip") && resourcePickers[2].SelectedIndex == 0);
            await CaptureAsync(resourcesDialog, outputDirectory, "local-resource-management.png");
            resourcesDialog.Hide(); await resourcesTask;
            var resourceService = new LocalResourceService(App.Workspace.Core);
            var resourcePlan = await resourceService.PlanAsync(deletionSource, LocalResourceKind.Shader, resourceService.List(deletionSource, LocalResourceKind.Shader).Single(), LocalResourceAction.Enable);
            var resourcePreviewTask = deletionPage.ShowResourcePreviewAsync(deletionSource, resourcePlan); var resourcePreview = await WaitForDialogAsync(resourcePreviewTask);
            Check("resource preview explains backup and exact source and destination", ((TextBlock)resourcePreview.Content).Text.Contains(resourcePlan.Target) && ((TextBlock)resourcePreview.Content).Text.Contains(resourcePlan.Entry.RelativePath) && resourcePreview.PrimaryButtonText == "备份并执行");
            resourcePreview.Hide(); await resourcePreviewTask;
            Check("cancelling resource selection and preview preserves resources with no task", File.ReadAllText(resourceFile) == "ui-resource" && File.ReadAllText(shaderFile) == "ui-shader" && App.Workspace.Tasks.Count == 0);
            File.Delete(resourceFile); File.Delete(shaderFile);
            var healthTask = deletionPage.ShowHealthDialogAsync();
            var healthDialog = await WaitForDialogAsync(healthTask);
            var healthPanel = (StackPanel)((ScrollViewer)healthDialog.Content).Content;
            Check("health report displays all six categories and metadata failures", healthPanel.Children.OfType<TextBlock>().Count(text => text.Text.StartsWith("通过 · ") || text.Text.StartsWith("未通过 · ")) == 6 && healthPanel.Children.OfType<TextBlock>().Any(text => text.Text.StartsWith("未通过 · 版本配置")));
            Check("missing version metadata offers no unconfirmed repair", string.IsNullOrEmpty(healthDialog.PrimaryButtonText));
            await CaptureAsync(healthDialog, outputDirectory, "instance-health-report.png");
            healthDialog.Hide(); await healthTask;
            Check("closing health report preserves instance and creates only an inspection task", File.Exists(deletionMetadata) && App.Workspace.Tasks.Count == 1 && App.Workspace.Tasks.Single().Name.StartsWith("健康检查 ") && App.Workspace.Tasks.Single().Status == "已完成");
            App.Workspace.RemoveTask(App.Workspace.Tasks.Single());
            var healthSource = App.Workspace.SelectedInstance!.Source!;
            var originalHealthJava = healthSource.JavaPath;
            healthSource.JavaPath = Path.Combine(App.Workspace.Core.DataDirectory, "missing-health-java.exe");
            App.Workspace.Core.Instances.Save(healthSource);
            var healthVersionPath = Storage.Child(App.Workspace.Settings.GameDirectory, $"versions/{healthSource.VersionId}/{healthSource.VersionId}.json");
            Storage.Write(healthVersionPath, new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = healthSource.VersionId, ["mainClass"] = "FixtureMain", ["javaVersion"] = new System.Text.Json.Nodes.JsonObject { ["majorVersion"] = 17 },
                ["libraries"] = new System.Text.Json.Nodes.JsonArray(), ["downloads"] = new System.Text.Json.Nodes.JsonObject { ["client"] = new System.Text.Json.Nodes.JsonObject { ["url"] = "https://fixture.invalid/health-client", ["sha1"] = new string('a', 40), ["size"] = 3 } }
            });
            App.Workspace.Reload();
            var repairableHealthTask = deletionPage.ShowHealthDialogAsync();
            var repairableHealthDialog = await WaitForDialogAsync(repairableHealthTask);
            Check("repairable health report offers explicit file repair", repairableHealthDialog.PrimaryButtonText == "修复游戏文件");
            repairableHealthDialog.Hide(); await repairableHealthTask;
            var healthJarPath = Path.Combine(Path.GetDirectoryName(healthVersionPath)!, healthSource.VersionId + ".jar");
            Check("closing repairable health report downloads no missing client", !File.Exists(healthJarPath) && App.Workspace.Tasks.Single().Name.StartsWith("健康检查 "));
            App.Workspace.RemoveTask(App.Workspace.Tasks.Single());
            File.Delete(healthVersionPath); healthSource.JavaPath = originalHealthJava; App.Workspace.Core.Instances.Save(healthSource); App.Workspace.Reload();
            var importDialogTask = deletionPage.ShowImportDialogAsync();
            var importDialog = await WaitForDialogAsync(importDialogTask);
            var importMode = ((StackPanel)importDialog.Content).Children.OfType<ComboBox>().Single();
            Check("instance import defaults to reuse and offers independent copying", importMode.SelectedIndex == 0 && importMode.Items.Count == 2);
            importDialog.Hide(); await importDialogTask;
            var migrationSource = Path.Combine(App.Workspace.Core.DataDirectory, "migration-source");
            var migrationStore = new InstanceStore(migrationSource);
            var migrationInstance = new GameInstance { Id = "migration-ui", Name = "复制迁入测试", VersionId = "migration-ui" };
            migrationStore.Save(migrationInstance);
            var migrationClient = Storage.Child(migrationSource, "versions/migration-ui/migration-ui.jar"); Directory.CreateDirectory(Path.GetDirectoryName(migrationClient)!); File.WriteAllBytes(migrationClient, [1, 2, 3]);
            Storage.Write(Storage.Child(migrationSource, "versions/migration-ui/migration-ui.json"), new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = "migration-ui", ["mainClass"] = "FixtureMain", ["libraries"] = new System.Text.Json.Nodes.JsonArray(),
                ["downloads"] = new System.Text.Json.Nodes.JsonObject { ["client"] = new System.Text.Json.Nodes.JsonObject { ["url"] = "https://fixture.invalid/migration-client", ["sha1"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(new byte[] { 1, 2, 3 })), ["size"] = 3 } }
            });
            var migrationWorld = Path.Combine(migrationStore.GameDirectory(migrationInstance), "saves/World/level.dat"); Directory.CreateDirectory(Path.GetDirectoryName(migrationWorld)!); File.WriteAllText(migrationWorld, "source-world");
            var migrationPickerTask = deletionPage.ShowMigrationDialogAsync(migrationSource);
            var migrationPickerDialog = await WaitForDialogAsync(migrationPickerTask);
            Check("copy import picker lists actual source instances", ((StackPanel)migrationPickerDialog.Content).Children.OfType<ComboBox>().Single().Items[0].ToString()!.Contains("复制迁入测试"));
            migrationPickerDialog.Hide(); await migrationPickerTask;
            var migrationPlan = await new InstanceMigrationService(App.Workspace.Core).PrepareAsync(migrationSource, migrationInstance);
            var migrationPreviewTask = deletionPage.ShowMigrationPreviewAsync(migrationPlan);
            var migrationPreviewDialog = await WaitForDialogAsync(migrationPreviewTask);
            var migrationSummary = ((StackPanel)((ScrollViewer)migrationPreviewDialog.Content).Content).Children.OfType<TextBlock>().First().Text;
            Check("copy preview identifies both roots runtime and content counts", migrationSummary.Contains(migrationSource) && migrationSummary.Contains(App.Workspace.Settings.GameDirectory) && migrationPlan.RuntimeFiles == 2 && migrationPlan.ContentFiles == 1);
            await CaptureAsync(migrationPreviewDialog, outputDirectory, "instance-migration-preview.png");
            migrationPreviewDialog.Hide(); await migrationPreviewTask;
            Check("cancelling copy preview preserves source and publishes no instance", File.ReadAllText(migrationWorld) == "source-world" && !Directory.Exists(Path.Combine(App.Workspace.Settings.GameDirectory, "instances", migrationPlan.InstanceId)) && App.Workspace.Tasks.Count == 0);
            var png = Path.Combine(AppContext.BaseDirectory, "Assets", "Steve.png");
            var decoded = await Controls.PlayerPreview.DecodeAsync(png, false, default);
            Check("skin PNG decodes into normalized pixels", decoded.Bgra.Length == 64 * 64 * 4);
            var invalidSkin = Path.Combine(App.Workspace.Core.DataDirectory, "invalid-skin.png");
            File.WriteAllBytes(invalidSkin, [137, 80, 78, 71, 13, 10, 26, 10]);
            var invalidRejected = false;
            try { await Controls.PlayerPreview.DecodeAsync(invalidSkin, false, default); } catch (Exception) { invalidRejected = true; }
            Check("skin decoder rejects truncated PNG before saving", invalidRejected);
            var capePath = Path.Combine(App.Workspace.Core.DataDirectory, "verification-cape.png");
            var capePixels = new byte[128 * 64 * 4];
            for (var i = 0; i < capePixels.Length; i += 4) { capePixels[i + 2] = 230; capePixels[i + 3] = 255; }
            using (var capeFile = File.Open(capePath, FileMode.Create, FileAccess.ReadWrite))
            using (var capeStream = capeFile.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, capeStream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 128, 64, 96, 96, capePixels);
                await encoder.FlushAsync();
            }
            var decodedCape = await Controls.PlayerPreview.DecodeCapeAsync(capePath, default);
            Check("scaled cape PNG decodes into 64x32 preview atlas", decodedCape.Bgra.Length == 64 * 32 * 4 && decodedCape.Bgra[2] == 230);
            window.Navigate("accounts"); await Task.Delay(150);
            var accountsPage = (AccountsPage)window.PageFrame.Content;
            var addAccountTask = accountsPage.ShowAddAccountAsync();
            var addAccountDialog = await WaitForDialogAsync(addAccountTask);
            var accountInputs = ((StackPanel)addAccountDialog.Content).Children;
            var accountType = accountInputs.OfType<ComboBox>().First();
            var loginMethod = accountInputs.OfType<ComboBox>().Last();
            Check("Microsoft login methods hidden for offline accounts", loginMethod.Visibility == Visibility.Collapsed);
            accountType.SelectedIndex = 1;
            Check("Microsoft offers browser default and device fallback", loginMethod.Visibility == Visibility.Visible && loginMethod.SelectedIndex == 0 && loginMethod.Items.Count == 2);
            addAccountDialog.Hide(); await addAccountTask;
            var accountCount = App.Workspace.Accounts.Count;
            var deviceCancelled = false;
            var deviceTask = accountsPage.ShowDeviceLoginAsync("fixture", async (show, ct) =>
            {
                show(new("ABCD-EFGH", new Uri("https://www.microsoft.com/link"), DateTimeOffset.UtcNow.AddMinutes(5)));
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { deviceCancelled = true; throw; }
                throw new InvalidOperationException("Unreachable");
            });
            var deviceDialog = await WaitForDialogAsync(deviceTask);
            var deviceInputs = ((StackPanel)deviceDialog.Content).Children;
            Check("device code and authorization URL are selectable read-only fields", deviceInputs.OfType<TextBox>().Count(input => input.IsReadOnly) == 2 && deviceInputs.OfType<TextBox>().Any(input => input.Text == "ABCD-EFGH") && deviceInputs.OfType<TextBox>().Any(input => input.Text == "https://www.microsoft.com/link"));
            Check("device authorization page opens only on explicit button action", deviceInputs.OfType<Button>().Single().IsEnabled);
            await CaptureAsync(deviceDialog, outputDirectory, "microsoft-device-login.png");
            deviceDialog.Hide(); await deviceTask;
            Check("closing device login cancels polling without adding an account", deviceCancelled && App.Workspace.Accounts.Count == accountCount);
            var preview = (Controls.PlayerPreview)((AccountsPage)window.PageFrame.Content).FindName("AccountPreview");
            await preview.ApplyAppearanceAsync(new(new(png, false), capePath), default);
            Check("account preview accepts combined skin and cape", preview.ActualHeight > 0);
            await CaptureAsync(window.LayoutRoot, outputDirectory, "account-cape-preview.png");
            window.ApplyTheme("Dark"); window.Navigate("instances"); await Task.Delay(150);
            var instances = (InstancesPage)window.PageFrame.Content;
            var shortcutDialogTask = instances.ShowShortcutDialogAsync();
            var shortcutDialog = await WaitForDialogAsync(shortcutDialogTask);
            var shortcutPanel = (StackPanel)shortcutDialog.Content;
            var shortcutPath = shortcutPanel.Children.OfType<TextBox>().Single();
            Check("shortcut dialog defaults to desktop lnk and identifies bound game root", shortcutPath.Text.EndsWith(".lnk") && shortcutPanel.Children.OfType<TextBlock>().Any(text => text.Text.Contains(App.Workspace.Settings.GameDirectory)));
            var cancelledShortcut = Path.Combine(App.Workspace.Core.DataDirectory, "cancelled-shortcut.lnk");
            shortcutPath.Text = cancelledShortcut;
            await CaptureAsync(shortcutDialog, outputDirectory, "instance-shortcut-dialog.png");
            shortcutDialog.Hide(); await shortcutDialogTask;
            Check("cancelling shortcut dialog writes no file", !File.Exists(cancelledShortcut));
            var managedInstance = App.Workspace.SelectedInstance!.Source!;
            var managedGame = App.Workspace.Core.Instances.GameDirectory(managedInstance);
            Directory.CreateDirectory(Path.Combine(managedGame, "mods"));
            var managedBytes = new byte[] { 1, 2, 3 }; File.WriteAllBytes(Path.Combine(managedGame, "mods", "verification-managed.jar"), managedBytes);
            Storage.Write(Path.Combine(managedGame, ".nscl-content.json"), new System.Text.Json.Nodes.JsonObject
            {
                ["mods"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["fixture-project"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["version"] = new System.Text.Json.Nodes.JsonObject { ["project_id"] = "fixture-project", ["id"] = "fixture-version", ["name"] = "受管验证模组", ["version_number"] = "1.0", ["dependencies"] = new System.Text.Json.Nodes.JsonArray() },
                        ["file"] = new System.Text.Json.Nodes.JsonObject { ["path"] = "mods/verification-managed.jar", ["size"] = 3, ["hashes"] = new System.Text.Json.Nodes.JsonObject { ["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(managedBytes)) } }
                    }
                },
                ["pinned"] = new System.Text.Json.Nodes.JsonArray("fixture-project")
            });
            var managedTask = instances.ShowManagedContentAsync(); var managedDialog = await WaitForDialogAsync(managedTask);
            var managedPanel = (StackPanel)((ScrollViewer)managedDialog.Content).Content;
            Check("managed content dialog shows registry identity lock and file verification", managedPanel.Children.OfType<CheckBox>().Single().Content.ToString()!.Contains("受管验证模组") && managedPanel.Children.OfType<CheckBox>().Single().Content.ToString()!.Contains("校验通过"));
            await CaptureAsync(managedDialog, outputDirectory, "managed-content-dialog.png");
            managedDialog.Hide(); await managedTask;
            Check("cancelling managed removal preserves file and registry", File.Exists(Path.Combine(managedGame, "mods", "verification-managed.jar")) && (await new ManagedContentService(App.Workspace.Core).ListAsync(managedInstance)).Count == 1);
            var query = (AutoSuggestBox)instances.FindName("Search"); query.Text = "Fabric"; await Task.Delay(500);
            Check("real instance filtering", instances.ViewModel.Filtered.Count == 1 && instances.ViewModel.Filtered[0].Loader == "Fabric");
            query.Text = "missing-instance"; await Task.Delay(500);
            Check("empty search state", instances.ViewModel.Filtered.Count == 0);
            query.Text = ""; await Task.Delay(400); ((ComboBox)instances.FindName("GroupFilter")).SelectedIndex = 1; await Task.Delay(150);
            Check("pinned filter", instances.ViewModel.Filtered.Count == 1 && instances.ViewModel.Filtered[0].IsPinned);
            ((ComboBox)instances.FindName("GroupFilter")).SelectedIndex = 0; await Task.Delay(100);
            var detailsTask = instances.ShowDetailsAsync();
            var details = await WaitForDialogAsync(detailsTask);
            Check("instance details are backed by disk content", details.Content is TabView { TabItems.Count: 5 });
            var launchTab = (TabViewItem)((TabView)details.Content).TabItems[4];
            var launchPanel = (StackPanel)((ScrollViewer)launchTab.Content).Content;
            Check("instance launch settings inherit global preferences until overridden", launchPanel.Children.OfType<CheckBox>().Single().IsChecked == true && launchPanel.Children.OfType<StackPanel>().Single().Children.OfType<Control>().All(input => !input.IsEnabled));
            await CaptureAsync(details, outputDirectory, "instance-dialog.png"); details.Hide(); await detailsTask;
            var backupInstance = App.Workspace.SelectedInstance!.Source!;
            var saves = Path.Combine(App.Workspace.Core.Instances.GameDirectory(backupInstance), "saves", "fixture"); Directory.CreateDirectory(saves); File.WriteAllText(Path.Combine(saves, "level.dat"), "verification-world");
            var worldDetailsTask = instances.ShowDetailsAsync(); var worldDetails = await WaitForDialogAsync(worldDetailsTask);
            var worldsTab = (TabViewItem)((TabView)worldDetails.Content).TabItems[1];
            var worldsPanel = (StackPanel)((ScrollViewer)worldsTab.Content).Content;
            Check("instance worlds expose per-world backup selection", worldsPanel.Children.OfType<CheckBox>().Single().Content as string == "备份世界：fixture" && worldDetails.SecondaryButtonText == "备份所选世界");
            worldDetails.Hide(); await worldDetailsTask;
            var cloneTask = instances.ShowCloneDialogAsync(); var cloneDialog = await WaitForDialogAsync(cloneTask);
            Check("clone dialog exposes independent saves screenshots and server selections", ((StackPanel)cloneDialog.Content).Children.OfType<CheckBox>().Count() == 3 && ((StackPanel)cloneDialog.Content).Children.OfType<CheckBox>().All(box => box.IsChecked == true));
            cloneDialog.Hide(); await cloneTask;
            Check("cancelling clone does not create an instance", App.Workspace.Core.Instances.List().Count == 3);
            var legacyImportTask = instances.ShowLegacySnapshotDialogAsync(); var legacyImportDialog = await WaitForDialogAsync(legacyImportTask);
            Check("legacy snapshot import requests an explicit snapshot directory", ((StackPanel)legacyImportDialog.Content).Children.OfType<TextBox>().Single().Header as string == "包含 snapshot.json 和 data 的 snapshot-* 目录绝对路径");
            Check("legacy snapshot import explains declared custom root support", ((StackPanel)legacyImportDialog.Content).Children.OfType<TextBlock>().Any(text => text.Text.Contains("支持清单声明的自定义附加根目录")));
            Check("legacy snapshot import explains disabled resource pack and shader support", ((StackPanel)legacyImportDialog.Content).Children.OfType<TextBlock>().Any(text => text.Text.Contains(".nscl/disabled") && text.Text.Contains("资源包和光影")));
            legacyImportDialog.Hide(); await legacyImportTask;
            Check("cancelling legacy import starts no task", App.Workspace.Tasks.Count == 0);
            var automaticPath = await App.Workspace.Core.Instances.CreateAutomaticBackupAsync(backupInstance, new());
            App.Workspace.Core.Instances.SetBackupPinned(backupInstance, automaticPath!, true);
            var backupTask = instances.ShowBackupDialogAsync(); var backupDialog = await WaitForDialogAsync(backupTask);
            var backupPanel = (StackPanel)backupDialog.Content;
            Check("backup dialog shows automatic scope and persisted pin", backupPanel.Children.OfType<CheckBox>().Single().IsChecked == true && backupPanel.Children.OfType<ComboBox>().Single().SelectedItem.ToString()!.Contains("自动存档"));
            Check("saves-only backup explains current disabled resources stay intact", backupPanel.Children.OfType<TextBlock>().Any(text => text.Text.Contains("未声明禁用资源范围")));
            await CaptureAsync(backupDialog, outputDirectory, "backup-policy-dialog.png"); backupDialog.Hide(); await backupTask;
            Check("closing backup dialog does not restore content", App.Workspace.Core.Instances.Snapshots(backupInstance).Count == 1);
            var worldPath = await App.Workspace.Core.Instances.BackupWorldAsync(backupInstance, "fixture");
            var worldRestoreTask = instances.ShowBackupDialogAsync(); var worldRestoreDialog = await WaitForDialogAsync(worldRestoreTask);
            Check("world backup restore label identifies selected world", ((StackPanel)worldRestoreDialog.Content).Children.OfType<ComboBox>().Single().Items.Cast<string>().Any(label => label.Contains("世界 fixture")) && App.Workspace.Core.Instances.Snapshots(backupInstance).Any(snapshot => snapshot.Path == worldPath && snapshot.World == "fixture"));
            worldRestoreDialog.Hide(); await worldRestoreTask;
            var customBackupFile = Path.Combine(App.Workspace.Core.Instances.GameDirectory(backupInstance), "ui-custom/config.txt"); Directory.CreateDirectory(Path.GetDirectoryName(customBackupFile)!); File.WriteAllText(customBackupFile, "custom-ui-content");
            var disabledResourceFile = Path.Combine(App.Workspace.Core.Instances.GameDirectory(backupInstance), ".nscl/disabled/resourcepacks/Verify/pack.mcmeta"); Directory.CreateDirectory(Path.GetDirectoryName(disabledResourceFile)!); File.WriteAllText(disabledResourceFile, "{}");
            await App.Workspace.Core.Instances.BackupAsync(backupInstance, extraRoots: ["ui-custom"]);
            var extraBackupTask = instances.ShowBackupDialogAsync(); var extraBackupDialog = await WaitForDialogAsync(extraBackupTask);
            var extraBackupPanel = (StackPanel)extraBackupDialog.Content;
            Check("backup picker identifies custom snapshot scope", extraBackupPanel.Children.OfType<ComboBox>().Single().SelectedItem.ToString()!.Contains("附加范围 1 项"));
            Check("backup dialog names all custom roots before restoring", extraBackupPanel.Children.OfType<TextBlock>().Any(text => text.Text.Contains("将同时恢复这些附加根目录或文件") && text.Text.Contains("ui-custom")));
            Check("full snapshot explicitly identifies disabled resource scope", extraBackupPanel.Children.OfType<TextBlock>().Any(text => text.Text.Contains("包含禁用资源包与光影范围")) && App.Workspace.Core.Instances.Snapshots(backupInstance).First().DisabledContent);
            await CaptureAsync(extraBackupDialog, outputDirectory, "backup-extra-roots-dialog.png"); extraBackupDialog.Hide(); await extraBackupTask;
            Check("cancelling custom scope restore preserves live content", File.ReadAllText(customBackupFile) == "custom-ui-content");
            Check("cancelling disabled scope restore keeps resource disabled", File.Exists(disabledResourceFile) && !Directory.Exists(Path.Combine(App.Workspace.Core.Instances.GameDirectory(backupInstance), "resourcepacks/Verify")));
            window.Navigate("downloads"); await Task.Delay(120);
            App.Workspace.Settings.DefaultIsolation = "shared";
            var downloads = (DownloadsPage)window.PageFrame.Content;
            var installTask = downloads.ShowInstallDialogAsync(new GameVersionModel("1.21.4", "正式版", "验证数据"));
            var install = await WaitForDialogAsync(installTask);
            var nameField = ((StackPanel)install.Content).Children.OfType<TextBox>().Single();
            var isolationPicker = ((StackPanel)install.Content).Children.OfType<ComboBox>().First();
            Check("install dialog starts with configured shared isolation", isolationPicker.SelectedIndex == 1);
            var serializedJob = JsonSerializer.Deserialize<InstallJob>(JsonSerializer.Serialize(new InstallJob(new("fixture", "release", "https://fixture.invalid/no-network", "", ""), "Shared", "原版", Isolation: "shared"), Storage.Json), Storage.Json);
            Check("retry metadata persists installation isolation", serializedJob?.Isolation == "shared");
            nameField.Text = " "; await Task.Delay(80); Check("install rejects blank names", !install.IsPrimaryButtonEnabled);
            nameField.Text = "验证世界"; await Task.Delay(80); Check("install accepts valid names", install.IsPrimaryButtonEnabled);
            install.Hide(); await installTask; Check("cancelling installation does not create task", App.Workspace.Tasks.Count == 0);
            var runTask = App.Workspace.RunTaskAsync("取消回归", "仅验证取消与 UI 通知", async (progress, ct) => { progress.Report(new("正在运行", 1, 2)); await Task.Delay(TimeSpan.FromSeconds(10), ct); });
            await Task.Delay(80);
            var blockedDirectory = Path.Combine(App.Workspace.Core.DataDirectory, "blocked-directory-switch");
            var directoryBlocked = false;
            try { App.Workspace.SwitchGameDirectory(blockedDirectory); } catch (InvalidOperationException) { directoryBlocked = true; }
            Check("running task prevents directory switch before creating target", directoryBlocked && !Directory.Exists(blockedDirectory));
            var blockedDeletion = deletionPage.ShowDeletionDialogAsync();
            var blockedDeletionDialog = await WaitForDialogAsync(blockedDeletion);
            Check("running task blocks permanent deletion before preview", blockedDeletionDialog.Title as string == "永久删除失败");
            blockedDeletionDialog.Hide(); await blockedDeletion;
            var blockedHealth = deletionPage.ShowHealthDialogAsync();
            var blockedHealthDialog = await WaitForDialogAsync(blockedHealth);
            Check("running task prevents health inspection and repair", blockedHealthDialog.Title as string == "健康检查失败");
            blockedHealthDialog.Hide(); await blockedHealth;
            var blockedMigration = deletionPage.ShowMigrationDialogAsync(migrationSource);
            var blockedMigrationDialog = await WaitForDialogAsync(blockedMigration);
            Check("running task prevents instance copy before source selection", blockedMigrationDialog.Title as string == "复制迁入失败");
            blockedMigrationDialog.Hide(); await blockedMigration;
            var blockedResources = deletionPage.ShowResourcesAsync(); var blockedResourcesDialog = await WaitForDialogAsync(blockedResources);
            Check("running task prevents resource management", blockedResourcesDialog.Title as string == "管理资源失败");
            blockedResourcesDialog.Hide(); await blockedResources;
            var task = App.Workspace.Tasks.Single(); task.Cancellation.Cancel(); await runTask;
            Check("task cancellation terminates work", task.Status == "已取消" && !task.IsRunning);
            window.Navigate("tasks"); await Task.Delay(120);
            Check("task list displays real state", ((TasksPage)window.PageFrame.Content).FindName("TaskList") is ListView { Items.Count: 1 });
            await CaptureAsync(window.LayoutRoot, outputDirectory, "tasks-cancelled.png");
            window.Navigate("settings"); await Task.Delay(120);
            var settings = (SettingsPage)window.PageFrame.Content;
            Check("global launch editor loads saved settings", ((Controls.LaunchSettingsEditor)settings.FindName("GlobalLaunch")).Read().Width == App.Workspace.Settings.Launch.Width);
            Check("default isolation and backup policy controls load preferences", ((ComboBox)settings.FindName("DefaultIsolation")).SelectedIndex == 1 && ((NumberBox)settings.FindName("BackupKeepCount")).Value == 10 && ((NumberBox)settings.FindName("BackupMaxMiB")).Value == 4096);
            var globalEditor = (Controls.LaunchSettingsEditor)settings.FindName("GlobalLaunch");
            globalEditor.Load(new LaunchOptions { JvmArguments = ["-Dverification=value with spaces"], CustomResolution = true, Width = 1600, Height = 900, Fullscreen = true });
            ((NumberBox)settings.FindName("BackupKeepCount")).Value = 4; ((NumberBox)settings.FindName("BackupMaxMiB")).Value = 128;
            await settings.SaveSettingsAsync();
            using (var preferencesReloaded = new LauncherWorkspace(App.Workspace.Core.DataDirectory))
                Check("settings saves global launch isolation and retention preferences", preferencesReloaded.Settings.Launch.Width == 1600 && preferencesReloaded.Settings.Launch.Fullscreen && preferencesReloaded.Settings.DefaultIsolation == "shared" && preferencesReloaded.Settings.BackupPolicy.KeepCount == 4 && preferencesReloaded.Settings.BackupPolicy.MaxMiB == 128);
            var savedPreferences = File.ReadAllText(Path.Combine(App.Workspace.Core.DataDirectory, "settings.json"));
            globalEditor.Load(new LaunchOptions { GameArguments = ["--accessToken=private-fixture"] });
            var invalidPreferences = settings.SaveSettingsAsync(); var invalidDialog = await WaitForDialogAsync(invalidPreferences);
            Check("settings rejects identity overrides before modifying preferences", invalidDialog.Title as string == "启动或备份设置无效" && File.ReadAllText(Path.Combine(App.Workspace.Core.DataDirectory, "settings.json")) == savedPreferences);
            invalidDialog.Hide(); await invalidPreferences; globalEditor.Load(App.Workspace.Settings.Launch);
            Check("LittleSkin lookup switch follows saved preference", ((ToggleSwitch)settings.FindName("LittleSkinSkins")).IsOn == App.Workspace.Settings.LittleSkinSkins);
            ((ToggleSwitch)settings.FindName("AutoMemory")).IsOn = false;
            Check("manual memory enables input", ((Slider)settings.FindName("MemorySlider")).IsEnabled);
            ((ToggleSwitch)settings.FindName("AutoJava")).IsOn = false;
            Check("manual Java enables input", ((TextBox)settings.FindName("JavaPath")).IsEnabled);
            var originalDirectory = App.Workspace.Settings.GameDirectory; var originalSelection = App.Workspace.SelectedInstance?.Id;
            var otherDirectory = Path.Combine(App.Workspace.Core.DataDirectory, "other-games");
            new InstanceStore(otherDirectory).Save(new GameInstance { Id = "directory-switch-fixture", Name = "另一目录的实例", VersionId = "1.21.4" });
            settings.SwitchDirectory(otherDirectory);
            Check("directory switch reloads only target instances", App.Workspace.Instances.Count == 1 && App.Workspace.SelectedInstance?.Id == "directory-switch-fixture");
            Check("settings directory selector follows active root", ((ComboBox)settings.FindName("KnownDirectories")).SelectedItem as string == otherDirectory);
            var job = new InstallJob(new("fixture", "release", "https://fixture.invalid/no-network", "", ""), "目录绑定验证", "原版", GameDirectory: originalDirectory);
            var retryFixture = new DownloadTaskModel(job.Name, "验证任务目录绑定") { Installation = job, Status = "已中断，可重试" }; App.Workspace.Tasks.Add(retryFixture);
            var retryTask = App.Workspace.RetryAsync(retryFixture);
            var retryDialog = await WaitForDialogAsync(retryTask);
            Check("retry in another directory asks user to switch without starting work", retryDialog.Title as string == "请切换游戏目录" && !retryFixture.IsRunning);
            retryDialog.Hide(); await retryTask;
            Check("blocked retry retains original task", App.Workspace.Tasks.Contains(retryFixture));
            Check("saved installation retains its original game directory", JsonSerializer.Deserialize<InstallJob>(JsonSerializer.Serialize(job, Storage.Json), Storage.Json)?.GameDirectory == originalDirectory);
            App.Workspace.RemoveTask(retryFixture);
            ((ComboBox)settings.FindName("KnownDirectories")).SelectedItem = originalDirectory;
            Check("selecting directory stages path without switching immediately", App.Workspace.Settings.GameDirectory == otherDirectory && ((TextBox)settings.FindName("GameDirectory")).Text == originalDirectory);
            settings.SwitchDirectory(originalDirectory);
            Check("switching back restores previous instance selection", App.Workspace.SelectedInstance?.Id == originalSelection && App.Workspace.Instances.Count == 3);
            ((ComboBox)settings.FindName("KnownDirectories")).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 }); await Task.Delay(150);
            await CaptureAsync(window.LayoutRoot, outputDirectory, "settings-game-directories.png");
            settings.ForgetDirectory(otherDirectory);
            Check("forgetting directory leaves game files intact", Directory.Exists(otherDirectory) && ((ComboBox)settings.FindName("KnownDirectories")).Items.Count == 1);
            var highContrast = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["HighContrast"];
            var systemAccent = highContrast["BrandBrush"];
            ((ComboBox)settings.FindName("BannerStyle")).SelectedIndex = 2;
            ((TextBox)settings.FindName("BannerColor")).Text = "#234567";
            ((TextBox)settings.FindName("AccentColor")).Text = "#E89832";
            ((ToggleSwitch)settings.FindName("UseAccent")).IsOn = true;
            ((ToggleSwitch)settings.FindName("HideMultiplayer")).IsOn = true;
            await settings.SaveSettingsAsync();
            using (var appearanceReloaded = new LauncherWorkspace(App.Workspace.Core.DataDirectory))
                Check("appearance controls save banner accent and hidden navigation", appearanceReloaded.Settings.Appearance.BannerStyle == "Solid" && appearanceReloaded.Settings.Appearance.Accent == "#E89832" && appearanceReloaded.Settings.HideMultiplayer);
            Check("hidden multiplayer rejects navigation including shortcut route", !window.IsMultiplayerVisible);
            window.Navigate("multiplayer"); Check("hidden route cannot open multiplayer page", window.PageFrame.Content is SettingsPage);
            window.Navigate("home"); await Task.Delay(150);
            var personalizedHome = (HomePage)window.PageFrame.Content;
            Check("solid banner uses configured fallback color", ((Border)personalizedHome.FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.SolidColorBrush solid && solid.Color == Services.AppearanceUi.Color("#234567"));
            var darkResources = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Dark"];
            Check("custom accent updates brand brush without replacing high contrast resources", ((Microsoft.UI.Xaml.Media.SolidColorBrush)darkResources["BrandBrush"]).Color == Services.AppearanceUi.Color("#E89832") && ReferenceEquals(systemAccent, highContrast["BrandBrush"]));
            await CaptureAsync(window.LayoutRoot, outputDirectory, "personalized-home.png");
            App.Workspace.Settings.Appearance.BannerStyle = "Image"; App.Workspace.Settings.Appearance.ImagePath = Path.Combine(App.Workspace.Core.DataDirectory, "missing-banner.png");
            personalizedHome.ApplyBanner();
            Check("missing banner image falls back to configured color", ((Border)personalizedHome.FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.SolidColorBrush);
            App.Workspace.Settings.Appearance.ImagePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Steve.png"); personalizedHome.ApplyBanner(); await Task.Delay(150);
            Check("local banner image uses image brush", ((Border)personalizedHome.FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.ImageBrush);
            var corruptBanner = Path.Combine(App.Workspace.Core.DataDirectory, "corrupt-banner.png"); File.WriteAllText(corruptBanner, "invalid-image");
            App.Workspace.Settings.Appearance.ImagePath = corruptBanner; personalizedHome.ApplyBanner();
            var imageDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (((Border)personalizedHome.FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.ImageBrush && imageDeadline.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(50);
            Check("corrupt banner image asynchronously falls back", ((Border)personalizedHome.FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.SolidColorBrush);
            App.Workspace.Settings.HideMultiplayer = false; window.ApplyPreferences(); window.Navigate("multiplayer");
            Check("unhiding restores multiplayer navigation", window.IsMultiplayerVisible && window.PageFrame.Content is MultiplayerPage);
            App.Workspace.Settings.HideMultiplayer = true; window.ApplyPreferences();
            Check("hiding active multiplayer route returns home", window.PageFrame.Content is HomePage);
            App.Workspace.Settings.Appearance = new AppearanceSettings(); App.Workspace.Settings.HideMultiplayer = false; window.ApplyPreferences();
            Check("restoring defaults restores original brand and built-in illustration", ((Microsoft.UI.Xaml.Media.SolidColorBrush)darkResources["BrandBrush"]).Color == Services.AppearanceUi.Color("#B1EDC7") && ((Border)((HomePage)window.PageFrame.Content).FindName("BannerBackground")).Background is Microsoft.UI.Xaml.Media.ImageBrush);
            App.Workspace.Core.Save();
            var scale = window.LayoutRoot.XamlRoot.RasterizationScale;
            window.AppWindow.Resize(new((int)(900 * scale), (int)(700 * scale))); window.Navigate("home"); await Task.Delay(250);
            Check("compact home hides companion", ((HomePage)window.PageFrame.Content).FindName("PlayerCard") is Border { Visibility: Visibility.Collapsed });
            await CaptureAsync(window.LayoutRoot, outputDirectory, "compact-home.png");
            window.AppWindow.Resize(originalSize); window.Navigate("home"); await Task.Delay(180);
            await CaptureAsync(window.LayoutRoot, outputDirectory, "final-home.png");
            File.WriteAllText(Path.Combine(outputDirectory, "results.json"), JsonSerializer.Serialize(new { passed = true, results }, Storage.Json));
        }
        catch (Exception error) { File.WriteAllText(Path.Combine(outputDirectory, "results.json"), JsonSerializer.Serialize(new { passed = false, results, error = error.ToString() }, Storage.Json)); }
        finally { Ui.ActiveDialog?.Hide(); window.AppWindow.Resize(originalSize); window.Close(); }
    }
    private static async Task<ContentDialog> WaitForDialogAsync(Task operation)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (Ui.ActiveDialog is null && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (operation.IsCompleted) { await operation; break; }
            await Task.Delay(50);
        }
        return Ui.ActiveDialog ?? throw new InvalidOperationException("Expected dialog did not open within five seconds.");
    }
    private static async Task CaptureAsync(FrameworkElement root, string directory, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(root);
        var pixels = await bitmap.GetPixelsAsync();
        using var file = File.Open(Path.Combine(directory, name), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
    }
}

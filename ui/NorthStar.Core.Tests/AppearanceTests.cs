using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NorthStar.Core;

internal static class AppearanceTests
{
    private const string ProfileId = "0123456789abcdef0123456789abcdef";
    private static PlayerAccount Account() => new() { Id = Storage.OfflineUuid("Steve"), Name = "Steve", Kind = "offline" };
    private static void Check(bool value) { if (!value) throw new Exception("Appearance regression assertion failed."); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Profile(string skin, string cape, string id = ProfileId)
    {
        var texture = new { profileId = id, textures = new { SKIN = new { url = skin, metadata = new { model = "slim" } }, CAPE = new { url = cape } } };
        return Json(new { id, properties = new[] { new { name = "textures", value = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(texture)) } } });
    }
    public static void Register(Action<string, Func<Task>> test, string root)
    {
        test("LittleSkin retrieves skin and cape once, checks identity and sends no credentials", async () =>
        {
            var requests = 0; var lookups = 0;
            using var authentication = new AccountService(new DenyVault());
            using var service = new SkinService(authentication, Path.Combine(root, "appearance-fetch"), new AsyncHandler(async (request, ct) =>
            {
                requests++; Check(request.Headers.Authorization is null && !request.Headers.Contains("Cookie"));
                var uri = request.RequestUri!;
                if (uri.AbsolutePath.EndsWith("/api/profiles/minecraft"))
                {
                    lookups++; Check(await request.Content!.ReadAsStringAsync(ct) == "[\"Steve\"]");
                    return Json(new[] { new { id = ProfileId, name = "Steve" } });
                }
                if (uri.AbsolutePath.Contains("/sessionserver/")) return Profile("https://textures.littleskin.cn/skin", "https://textures.littleskin.cn/cape");
                Check(uri.Host == "textures.littleskin.cn");
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Png(64, uri.AbsolutePath == "/cape" ? 32 : 64)) };
            }));
            var appearance = await service.GetAppearanceAsync(Account());
            Check(lookups == 1 && requests == 4 && appearance.Skin?.Slim == true && File.Exists(appearance.CapePath));
            await service.GetAppearanceAsync(Account()); Check(requests == 6); // Profile refreshes, verified textures are reused.
            await File.WriteAllBytesAsync(appearance.CapePath!, [1, 2, 3]);
            await service.GetAppearanceAsync(Account()); Check(requests == 9);
            TexturePng.Validate(await File.ReadAllBytesAsync(appearance.CapePath!), cape: true);
            var localPath = Path.Combine(root, "appearance-local.png"); await File.WriteAllBytesAsync(localPath, Png(64, 64));
            await service.SaveLocalAsync(Account(), localPath, false);
            var withLocal = await service.GetAppearanceAsync(Account()); Check(!withLocal.Skin!.Slim && withLocal.CapePath == appearance.CapePath);
            using var offline = new SkinService(authentication, Path.Combine(root, "appearance-fetch"), new RequestHandler(_ => throw new HttpRequestException("fixture disconnected")));
            var cached = await offline.GetAppearanceAsync(Account()); Check(cached.Skin!.Path == withLocal.Skin.Path && cached.CapePath == appearance.CapePath);
            using var disabled = new SkinService(authentication, Path.Combine(root, "appearance-fetch"), new RequestHandler(_ => throw new Exception("Disabled lookup used network")));
            Check((await disabled.GetAppearanceAsync(Account(), allowOfflineLookup: false)).CapePath == appearance.CapePath);
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            await Reject<OperationCanceledException>(() => offline.GetAppearanceAsync(Account(), cancellation.Token));
        });
        test("appearance rejects foreign origins, wrong profiles, redirects and corrupt PNG without publishing cache", async () =>
        {
            using var authentication = new AccountService(new DenyVault());
            foreach (var mode in new[] { "origin", "identity", "redirect", "png", "port" })
            {
                var textures = 0; var directory = Path.Combine(root, "appearance-invalid-" + mode);
                using var service = new SkinService(authentication, directory, new RequestHandler(request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/api/profiles/minecraft")) return Json(new[] { new { id = ProfileId, name = "Steve" } });
                    if (path.Contains("/sessionserver/"))
                        return Profile("https://textures.littleskin.cn/skin", mode == "origin" ? "https://untrusted.invalid/cape?token=private" : mode == "port" ? "https://textures.littleskin.cn:8443/cape" : "https://textures.littleskin.cn/cape", mode == "identity" ? new string('f', 32) : ProfileId);
                    textures++;
                    if (mode == "redirect") return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://untrusted.invalid/") } };
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10]) };
                }));
                if (mode == "redirect") await Reject<HttpRequestException>(() => service.GetAppearanceAsync(Account()));
                else await Reject<InvalidDataException>(() => service.GetAppearanceAsync(Account()));
                if (mode is "origin" or "identity" or "port") Check(textures == 0);
                Check(service.CachedAppearance(Account()) is { Skin: null, CapePath: null });
            }
        });
        test("PNG validation bounds cape sizes and rejects CRC, truncated data and invalid scanline filters", async () =>
        {
            TexturePng.Validate(Png(64, 64)); TexturePng.Validate(Png(128, 64), cape: true);
            var corrupt = Png(64, 64); corrupt[45] ^= 1;
            foreach (var bytes in new[] { corrupt, Png(64, 64)[..^12], Png(64, 64, 5), Png(64, 64, truncatePixels: true), new byte[TexturePng.MaximumBytes + 1] })
                await Reject<InvalidDataException>(() => { TexturePng.Validate(bytes); return Task.CompletedTask; });
            await Reject<InvalidDataException>(() => { TexturePng.Validate(Png(64, 32), slim: true); return Task.CompletedTask; });
            await Reject<InvalidDataException>(() => { TexturePng.Validate(Png(64, 64), cape: true); return Task.CompletedTask; });
            await Reject<InvalidDataException>(() => { TexturePng.Validate(Png(64, int.MinValue + 32), cape: true); return Task.CompletedTask; });
        });
        test("cape renderer normalizes scaled atlas, rotates with player and respects transparent pixels", () =>
        {
            var pixels = new byte[128 * 64 * 4];
            for (var i = 0; i < pixels.Length; i += 4) { pixels[i + 2] = 240; pixels[i + 3] = 255; }
            var cape = SkinRenderer.NormalizeCape(pixels, 128, 64); Check(cape.Bgra.Length == 64 * 32 * 4);
            var skinPixels = new byte[64 * 64 * 4];
            for (var i = 0; i < skinPixels.Length; i += 4) { skinPixels[i] = 200; skinPixels[i + 3] = 255; }
            var skin = new SkinTexture(skinPixels);
            var plain = SkinRenderer.Render(skin, MathF.PI, 0);
            var equipped = SkinRenderer.Render(skin, MathF.PI, 0, cape: cape);
            Check(!plain.SequenceEqual(equipped));
            Check(equipped.Where((value, index) => index % 4 == 2 && value > 150).Count() > 500);
            Check(plain.SequenceEqual(SkinRenderer.Render(skin, MathF.PI, 0, cape: new(new byte[64 * 32 * 4]))));
            Check(!equipped.SequenceEqual(SkinRenderer.Render(skin, 1, .1f, cape: cape)));
            return Task.CompletedTask;
        });
        test("Rust local skin and LittleSkin caches migrate from NSCL, retain models and never replace newer previews", async () =>
        {
            var parent = Path.Combine(root, "legacy-appearance"); var source = Path.Combine(parent, "NSCL");
            WriteLegacy(source);
            Storage.Write(Path.Combine(source, "cache/local-skins", Account().Id + ".json"), new { model = "Slim", png = Convert.ToBase64String(Png(64, 64)) });
            var little = Path.Combine(source, "cache/littleskin"); Directory.CreateDirectory(little);
            await File.WriteAllBytesAsync(Path.Combine(little, "steve.png"), Png(64, 64)); await File.WriteAllTextAsync(Path.Combine(little, "steve.model"), "slim");
            await File.WriteAllBytesAsync(Path.Combine(little, "steve.cape.png"), Png(128, 64));
            using var workspace = new LauncherWorkspace(Path.Combine(root, "legacy-appearance-imported"), new DenyVault());
            LegacyImport.Import(workspace, parent);
            using var service = new SkinService(workspace.Authentication, workspace.DataDirectory, new RequestHandler(_ => throw new Exception("Migration requested network")));
            var appearance = service.CachedAppearance(Account());
            Check(appearance.Skin?.Slim == true && File.Exists(appearance.CapePath) && !workspace.Settings.LittleSkinSkins);
            var replacement = Path.Combine(root, "migration-replacement.png"); await File.WriteAllBytesAsync(replacement, Png(64, 64));
            await service.SaveLocalAsync(Account(), replacement, false);
            LegacyImport.Import(workspace, source); Check(service.CachedAppearance(Account()).Skin?.Slim == false);
            service.RemoveLocal(Account()); Check(service.CachedAppearance(Account()).Skin?.Slim == true);
            Check(File.Exists(Path.Combine(little, "steve.cape.png")) && workspace.Accounts.Count == 1);
        });
        test("malformed legacy texture cache is rejected before changing existing settings or writing skins", async () =>
        {
            var source = Path.Combine(root, "legacy-corrupt-appearance"); WriteLegacy(source);
            Storage.Write(Path.Combine(source, "cache/local-skins", Account().Id + ".json"), new { model = "Slim", png = "invalid-base64-private" });
            using var workspace = new LauncherWorkspace(Path.Combine(root, "legacy-corrupt-destination"), new DenyVault());
            workspace.Settings.GameDirectory = Path.Combine(root, "keep-game-directory"); workspace.AddOffline("KeepPlayer");
            var settingsFile = Path.Combine(workspace.DataDirectory, "settings.json"); var before = File.ReadAllText(settingsFile);
            await Reject<InvalidDataException>(() => { LegacyImport.Import(workspace, source); return Task.CompletedTask; });
            Check(File.ReadAllText(settingsFile) == before && workspace.Accounts.Single().Name == "KeepPlayer" && !Directory.Exists(Path.Combine(workspace.DataDirectory, "skins")));
        });
    }
    private static void WriteLegacy(string source)
    {
        Storage.Write(Path.Combine(source, "nscl-settings.json"), new { game_directory = Path.Combine(source, "games"), memory = 6144, littleskin_skins = false });
        Storage.Write(Path.Combine(source, "nscl-accounts.json"), new { accounts = new[] { new { id = Account().Id, name = "Steve", kind = "offline" } } });
    }
    internal static byte[] Png(int width, int height, byte filter = 0, bool truncatePixels = false)
    {
        using var png = new MemoryStream(); png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(string type, byte[] data)
        {
            Span<byte> number = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(number, data.Length); png.Write(number);
            var payload = Encoding.ASCII.GetBytes(type).Concat(data).ToArray(); png.Write(payload);
            uint crc = 0xffffffff;
            foreach (byte item in payload) { crc ^= item; for (int k = 0; k < 8; k++) crc = (crc & 1) == 1 ? 0xedb88320 ^ (crc >> 1) : crc >> 1; }
            BinaryPrimitives.WriteUInt32BigEndian(number, crc ^ 0xffffffff); png.Write(number);
        }
        var header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height); header[8] = 8; header[9] = 6; Chunk("IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            var row = new byte[width * 4 + 1]; row[0] = filter;
            for (var i = 1; i < row.Length; i += 4) { row[i] = 230; row[i + 3] = 255; }
            for (var y = 0; y < (truncatePixels ? height - 1 : height); y++) zlib.Write(row);
        }
        Chunk("IDAT", compressed.ToArray()); Chunk("IEND", []); return png.ToArray();
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
}

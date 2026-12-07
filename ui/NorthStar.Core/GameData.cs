using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace NorthStar.Core;

public sealed record WorldInfo(string Directory, string Name, string Version, string Mode, DateTimeOffset? LastPlayed, TimeSpan? PlayTime, string? Error = null);
public static class GameData
{
    public static IReadOnlyList<WorldInfo> Worlds(string game)
    {
        var saves = Path.Combine(game, "saves");
        if (!Directory.Exists(saves)) return [];
        var worlds = new List<WorldInfo>();
        foreach (var directory in Directory.EnumerateDirectories(saves))
        {
            try
            {
                var path = Storage.Child(saves, Path.GetFileName(directory) + "/level.dat");
                if (!File.Exists(path)) continue;
                using var file = File.OpenRead(path); using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var data = new MemoryStream(); var buffer = new byte[65536]; int read;
                while ((read = gzip.Read(buffer)) > 0) { data.Write(buffer, 0, read); if (data.Length > 32 * 1024 * 1024) throw new InvalidDataException("世界元数据过大。"); }
                var parser = new NbtReader(data.ToArray());
                var values = parser.Read();
                var name = values.GetValueOrDefault("Data/LevelName") as string ?? Path.GetFileName(directory);
                var version = values.GetValueOrDefault("Data/Version/Name") as string ?? "未知版本";
                var mode = Convert.ToInt32(values.GetValueOrDefault("Data/GameType") ?? -1) switch { 0 => "生存", 1 => "创造", 2 => "冒险", 3 => "旁观", _ => "未知模式" };
                var played = values.GetValueOrDefault("Data/LastPlayed") is long milliseconds && milliseconds > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : (DateTimeOffset?)null;
                TimeSpan? time = null;
                var stats = Path.Combine(directory, "stats");
                if (Directory.Exists(stats))
                {
                    long ticks = 0;
                    foreach (var stat in Directory.EnumerateFiles(stats, "*.json").Take(1000))
                    {
                        if (new FileInfo(stat).Length > 4 * 1024 * 1024) continue;
                        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(stat));
                        ticks += json?["stats"]?["minecraft:custom"]?["minecraft:play_time"]?.GetValue<long>() ?? json?["stats"]?["minecraft:custom"]?["minecraft:play_one_minute"]?.GetValue<long>() ?? 0;
                    }
                    time = TimeSpan.FromSeconds(ticks / 20d);
                }
                worlds.Add(new(directory, name, version, mode, played, time));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
            { worlds.Add(new(directory, Path.GetFileName(directory), "", "", null, null, error.Message)); }
        }
        return worlds.OrderByDescending(w => w.LastPlayed).ToArray();
    }
    private sealed class NbtReader(byte[] bytes)
    {
        private int offset, count;
        private readonly Dictionary<string, object> values = [];
        private ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > bytes.Length - offset) throw new InvalidDataException("NBT 数据被截断。");
            var result = bytes.AsSpan(offset, size); offset += size; return result;
        }
        private byte Byte() => Take(1)[0];
        private string Text() => Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))));
        private int Length(int multiplier)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(Take(4));
            if (length < 0 || length > 32 * 1024 * 1024 / multiplier) throw new InvalidDataException("NBT 数组大小无效。");
            return length;
        }
        public Dictionary<string, object> Read()
        {
            if (Byte() != 10) throw new InvalidDataException("NBT 根节点不是 Compound。");
            Text(); Payload(10, "", 0); return values;
        }
        private void Payload(byte type, string path, int depth)
        {
            if (depth > 64 || ++count > 200000) throw new InvalidDataException("NBT 嵌套或节点数量过大。");
            switch (type)
            {
                case 1: values[path] = (sbyte)Byte(); break;
                case 2: values[path] = BinaryPrimitives.ReadInt16BigEndian(Take(2)); break;
                case 3: values[path] = BinaryPrimitives.ReadInt32BigEndian(Take(4)); break;
                case 4: values[path] = BinaryPrimitives.ReadInt64BigEndian(Take(8)); break;
                case 5: Take(4); break;
                case 6: Take(8); break;
                case 7: Take(Length(1)); break;
                case 8: values[path] = Text(); break;
                case 9:
                    var element = Byte(); var size = Length(1);
                    if (size > 200000 || element == 0 && size > 0) throw new InvalidDataException("NBT 列表无效。");
                    for (var i = 0; i < size; i++) Payload(element, path + "/" + i, depth + 1);
                    break;
                case 10:
                    while (true) { var child = Byte(); if (child == 0) break; var name = Text(); Payload(child, path.Length == 0 ? name : path + "/" + name, depth + 1); }
                    break;
                case 11: Take(Length(4) * 4); break;
                case 12: Take(Length(8) * 8); break;
                default: throw new InvalidDataException("未知 NBT 标签。");
            }
        }
    }
}

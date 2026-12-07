using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed record RelayIdentity(string Id, string Name, string Kind);
public sealed record RelayMember(RelayIdentity Identity, [property: JsonPropertyName("token_sha256")] string TokenSha256);
public sealed record RelayHostKey(string Id, [property: JsonPropertyName("token_sha256")] string TokenSha256);
public sealed class RelayAccessList
{
    public List<RelayMember> Members { get; set; } = [];
    [JsonPropertyName("host_keys")] public List<RelayHostKey> HostKeys { get; set; } = [];
    public static bool ValidId(string value) => Regex.IsMatch(value, "^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    public static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool Matches(string stored, string token)
    {
        if (!Regex.IsMatch(token, "^[0-9a-fA-F]{64}$") || !Regex.IsMatch(stored, "^[0-9a-fA-F]{64}$")) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(stored), SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
    public void Validate()
    {
        var ids = new HashSet<string>(); var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in Members)
        {
            if (!ValidId(member.Identity.Id) || !ids.Add(member.Identity.Id) || !Regex.IsMatch(member.Identity.Name, "^[A-Za-z0-9_]{3,16}$") || member.Identity.Kind is not ("offline" or "microsoft" or "external")) throw new InvalidDataException("成员身份无效或重复。");
            if (member.Identity.Kind == "offline" && Storage.OfflineUuid(member.Identity.Name) != member.Identity.Id) throw new InvalidDataException("离线账号 UUID 不匹配。");
            ValidateHash(member.TokenSha256, hashes);
        }
        foreach (var host in HostKeys)
        {
            if (!ValidId(host.Id) || !ids.Add(host.Id)) throw new InvalidDataException("房主凭证 ID 无效或重复。");
            ValidateHash(host.TokenSha256, hashes);
        }
    }
    private static void ValidateHash(string value, HashSet<string> hashes)
    {
        if (!Regex.IsMatch(value, "^[0-9a-fA-F]{64}$") || !hashes.Add(value)) throw new InvalidDataException("凭证摘要无效或重复。");
    }
    public static RelayAccessList Load(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) throw new IOException("凭证文件不存在或过大。");
        var list = Storage.Read<RelayAccessList>(path, () => throw new InvalidDataException("凭证文件不存在。")); list.Validate(); return list;
    }
    public RelayMember? Authenticate(string token) => Members.FirstOrDefault(m => Matches(m.TokenSha256, token));
    public string? AuthenticateHost(string token) => HostKeys.FirstOrDefault(h => Matches(h.TokenSha256, token))?.Id ?? Authenticate(token)?.Identity.Id;
    public string IssueMember(string kind, string id, string name)
    {
        if (kind == "offline") id = Storage.OfflineUuid(name);
        id = id.Replace("-", "").ToLowerInvariant();
        if (Members.Any(m => m.Identity.Id == id)) throw new InvalidOperationException("该账号已经登记。撤销旧凭证后再重新登记。");
        var token = Secret(); var member = new RelayMember(new(id, name, kind), Digest(token));
        Members.Add(member);
        try { Validate(); } catch { Members.Remove(member); throw; }
        return token;
    }
    public (string Id, string Token) IssueHost()
    {
        var id = Guid.NewGuid().ToString("N"); var token = Secret();
        HostKeys.Add(new(id, Digest(token))); Validate(); return (id, token);
    }
    public static T Edit<T>(string path, Func<RelayAccessList, T> edit)
    {
        path = Path.GetFullPath(path); var lockPath = Path.ChangeExtension(path, ".lock");
        using var guard = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var list = Load(path); var result = edit(list); list.Validate(); Storage.Write(path, list); return result;
    }
}

public sealed record RelayTicket(string Room, string Challenge, string Account, long Expires, byte[] Signature)
{
    private static byte[] Payload(string room, string challenge, string account, long expires) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new object[] { room, challenge, account, expires });
    public static RelayTicket Issue(string room, string challenge, string account, string key, DateTimeOffset? now = null)
    {
        if (!RelayAccessList.ValidId(room) || !RelayAccessList.ValidId(account) || !Regex.IsMatch(challenge, "^[0-9a-fA-F]{64}$")) throw new ArgumentException("联机票据参数无效。");
        var expires = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() + 15;
        return new(room, challenge, account, expires, HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Payload(room, challenge, account, expires)));
    }
    public bool Verify(string room, string challenge, string key, DateTimeOffset? now = null)
    {
        var time = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Room != room || Challenge != challenge || Expires < time || Expires > time + 30 || !RelayAccessList.ValidId(Account)) return false;
        return CryptographicOperations.FixedTimeEquals(Signature, HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Payload(Room, Challenge, Account, Expires)));
    }
}

using NorthStar.Core;

namespace NorthStar.Relay;

internal static class RelayAdmin
{
    public static int? Run(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--") || args[0] is "serve" or "serve-frpc") return null;
        try
        {
            if (args.Length < 2) throw new ArgumentException("用法：nscl-relay init|list|add-offline|add-microsoft|remove|issue-host|remove-host <凭证JSON> [身份参数]");
            var path = Path.GetFullPath(args[1]);
            if (args[0] == "init")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                System.Text.Json.JsonSerializer.Serialize(file, new RelayAccessList(), Storage.Json);
                Console.WriteLine("已创建空的凭证文件。"); return 0;
            }
            if (args[0] == "list")
            {
                var access = RelayAccessList.Load(path);
                foreach (var member in access.Members) Console.WriteLine($"{member.Identity.Id}\t{member.Identity.Name}\t{member.Identity.Kind}");
                foreach (var host in access.HostKeys) Console.WriteLine($"{host.Id}\thost-key");
                return 0;
            }
            var result = RelayAccessList.Edit(path, access => args[0] switch
            {
                "add-offline" when args.Length == 3 => access.IssueMember("offline", "", args[2]),
                "add-microsoft" when args.Length == 4 => access.IssueMember("microsoft", args[2], args[3]),
                "remove" when args.Length == 3 => RemoveMember(access, args[2]),
                "issue-host" when args.Length == 2 => IssueHost(access),
                "remove-host" when args.Length == 3 => RemoveHost(access, args[2]),
                _ => throw new ArgumentException("未知命令或参数数量错误。")
            });
            Console.WriteLine(result); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
    private static string RemoveMember(RelayAccessList access, string id)
    {
        if (access.Members.RemoveAll(m => m.Identity.Id == id.Replace("-", "").ToLowerInvariant()) == 0) throw new ArgumentException("没有此成员。");
        return "已撤销成员权限。";
    }
    private static string IssueHost(RelayAccessList access) { var issued = access.IssueHost(); return $"房主编号：{issued.Id}\n凭证仅显示本次，请私下交付：{issued.Token}"; }
    private static string RemoveHost(RelayAccessList access, string id)
    {
        if (access.HostKeys.RemoveAll(h => h.Id == id.Replace("-", "").ToLowerInvariant()) == 0) throw new ArgumentException("没有此房主编号。");
        return "已撤销房主凭证。";
    }
}

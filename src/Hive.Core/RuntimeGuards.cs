using System.Security.Cryptography;
using System.Text;

namespace Hive.Core;

public static class RuntimeGuards
{
    public static bool IsAllowedTransition(TaskStatus from, TaskStatus to) => (from, to) switch
    {
        (TaskStatus.Pending, TaskStatus.Working or TaskStatus.Blocked or TaskStatus.AwaitingApproval or TaskStatus.Cancelled) => true,
        (TaskStatus.Working, TaskStatus.Blocked or TaskStatus.AwaitingApproval or TaskStatus.Done or TaskStatus.Cancelled) => true,
        (TaskStatus.Blocked, TaskStatus.Pending or TaskStatus.Working or TaskStatus.AwaitingApproval or TaskStatus.Cancelled) => true,
        (TaskStatus.AwaitingApproval, TaskStatus.Pending or TaskStatus.Working or TaskStatus.Cancelled) => true,
        (TaskStatus.Done or TaskStatus.Cancelled, _) => false,
        _ => false
    };

    public static bool IsSafeNodePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return false;
        if (Path.IsPathRooted(path) && path.Contains("..", StringComparison.Ordinal)) return false;
        return !path.Split('/', '\\').Contains("..");
    }

    public static string Redact(string text, IEnumerable<string> secrets)
    {
        foreach (var secret in secrets.Where(s => !string.IsNullOrWhiteSpace(s)))
            text = text.Replace(secret, "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    public static string StableHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

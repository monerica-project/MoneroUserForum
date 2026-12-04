using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MoneroUserForum.Web.Support;

/// <summary>
/// Stops the same thread or reply from being saved twice when a member double-clicks or the
/// browser resends the form. The first submission claims a key made of the member, the place
/// (thread or new-thread title) and the text; an identical submission within the window is
/// treated as the same post. In memory, so it covers the bursts a double submit produces.
/// </summary>
public static class DoublePostGuard
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private static readonly Dictionary<string, DateTime> Recent = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static string Key(int authorId, string place, string? body)
    {
        var text = Regex.Replace((body ?? string.Empty).Trim(), @"\s+", " ");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(place + "\n" + text)));
        return authorId + "|" + hash;
    }

    /// <summary>True for the first submission; false when the same one was claimed within the window.</summary>
    public static bool TryClaim(string key, DateTime nowUtc)
    {
        lock (Gate)
        {
            if (Recent.Count > 2000)
            {
                foreach (var old in Recent.Where(kv => nowUtc - kv.Value >= Window).Select(kv => kv.Key).ToList())
                {
                    Recent.Remove(old);
                }
            }

            if (Recent.TryGetValue(key, out var at) && nowUtc - at < Window)
            {
                return false;
            }

            Recent[key] = nowUtc;
            return true;
        }
    }
}

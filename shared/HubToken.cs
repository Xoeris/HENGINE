using System;
using System.Security.Cryptography;
using System.Text;

namespace HENGINE;

/// <summary>
/// The launch pass the Hub gives the Editor it starts (environment variable HENGINE_HUB_TOKEN): "unixSeconds.hmac". The Editor
/// accepts it for a few minutes. It does not depend on the Hub still running (the Hub closes itself once the Editor starts).
/// Shared by both programs (the Hub compiles this file too). A guard against double-clicking the Editor, not a security lock.
/// </summary>
internal static class HubToken
{
    public const string EnvName = "HENGINE_HUB_TOKEN";
    private const string Secret = "HENGINE-Engine-Hub-launch-v1";
    private const long MaxAgeSeconds = 600;

    public static string Create()
    {
        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return t + "." + Mac(t);
    }

    public static bool Valid(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        int dot = token.IndexOf('.');
        if (dot <= 0 || !long.TryParse(token.AsSpan(0, dot), out long t)) return false;
        long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t;
        if (age < -60 || age > MaxAgeSeconds) return false;
        return string.Equals(token[(dot + 1)..], Mac(t), StringComparison.Ordinal);
    }

    private static string Mac(long t) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(t.ToString())));
}

using System;
using System.Security.Cryptography;
using IO = System.IO;
using Microsoft.Win32;

namespace HENGINE;

// ── License Manager (unchanged from WPF - pure .NET, no UI framework dependency) ──
public static class LicenseManager
{
    public static bool IsPro { get; private set; }
    // The Hub (activates) and the Editor (reads) are separate programs in separate folders, so the key is per user.
    private static string KeyFile => IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HENGINE", "HENGINE.key");

    public static string HWID { get; private set; } = string.Empty;

    public static void Init()
    {
        HWID = GetHardwareId();
        IsPro = VerifyLicense();
    }

    private static string GetHardwareId()
    {
        try
        {
            using var view = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = view.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid")?.ToString()?.ToUpperInvariant() ?? "UNKNOWN-HWID";
        }
        catch { return "UNKNOWN-HWID"; }
    }

    public static bool VerifyLicense()
    {
        string keyPath = KeyFile;
        if (!IO.File.Exists(keyPath)) return false;
        try
        {
            string[] parts = IO.File.ReadAllText(keyPath).Trim().Split('-');
            if (parts.Length != 2) return false;
            return ComputeHash(HWID + parts[0]) == parts[1];
        }
        catch { return false; }
    }

    public static bool Activate(string fullKey)
    {
        if (string.IsNullOrWhiteSpace(fullKey) || !fullKey.Contains("-")) return false;
        try
        {
            string[] parts = fullKey.Trim().Split('-');
            if (ComputeHash(HWID + parts[0]) == parts[1])
            {
                IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(KeyFile)!);
                IO.File.WriteAllText(KeyFile, fullKey.Trim());
                IsPro = true;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static string ComputeHash(string input)
    {
        using var sha = SHA256.Create();
        byte[] bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input + "HENGINE_SALT_2026_SECURE"));
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }
}

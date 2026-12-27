using System;
using System.IO;

namespace Elvi.Common;

/// <summary>
/// 统一四层目录解析器（Suites / Live / Runtime / Storage / Temp）。
/// 当检测到 ELVI_HOME 或上层目录存在 Runtime + Storage 时，自动按角色与全局分流；
/// 否则退回单目录模式，保持单独运行向后兼容。
/// </summary>
public static class ElviLayout
{
    public const string DefaultRole = "Default";

    public static string FindBaseDir(string csprojFileName)
    {
        string cwd = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(cwd, csprojFileName)))
            return cwd;

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, csprojFileName)))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "config.json")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        return AppContext.BaseDirectory;
    }

    /// <summary>
    /// 查找 Elvi 根目录（包含 Runtime 与 Storage 子目录）。未检测到则返回 null。
    /// </summary>
    public static string? FindElviHome()
    {
        string? envHome = Environment.GetEnvironmentVariable("ELVI_HOME");
        if (!string.IsNullOrWhiteSpace(envHome) && IsElviHome(envHome))
            return Path.GetFullPath(envHome);

        foreach (string seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            string? dir = seed;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                if (IsElviHome(dir))
                    return Path.GetFullPath(dir);
                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        return null;
    }

    private static bool IsElviHome(string dir) =>
        Directory.Exists(Path.Combine(dir, "Runtime")) &&
        Directory.Exists(Path.Combine(dir, "Storage"));

    /// <summary>
    /// 解析当前运行角色名（优先 ELVI_ROLE 环境变量，其次程序目录下的 elvi.role 文件）。
    /// </summary>
    public static string FindRole(string? fallbackBaseDir = null, string defaultRole = DefaultRole)
    {
        string? envRole = Environment.GetEnvironmentVariable("ELVI_ROLE");
        if (!string.IsNullOrWhiteSpace(envRole))
            return envRole.Trim();

        foreach (string? dir in new[] { AppContext.BaseDirectory, fallbackBaseDir })
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            string roleFile = Path.Combine(dir, "elvi.role");
            if (File.Exists(roleFile))
            {
                string content = File.ReadAllText(roleFile).Trim();
                if (!string.IsNullOrWhiteSpace(content))
                    return content;
            }
        }

        return defaultRole;
    }

    public static string ResolveGlobalConfigPath(string? elviHome, string fallbackBaseDir, string suiteName) =>
        elviHome != null
            ? EnsureParentDir(Path.Combine(elviHome, "Storage", "Global", $"{suiteName}.json"))
            : Path.Combine(fallbackBaseDir, "config.json");

    public static string ResolveGlobalDataDir(string? elviHome, string fallbackBaseDir, string subDirName) =>
        elviHome != null
            ? Path.Combine(elviHome, "Storage", "Global", subDirName)
            : Path.Combine(fallbackBaseDir, subDirName);

    public static string ResolveCharacterDir(string? elviHome, string fallbackBaseDir, string role) =>
        elviHome != null
            ? Path.Combine(elviHome, "Storage", "Character", role)
            : fallbackBaseDir;

    public static string ResolveCharacterConfigPath(string? elviHome, string fallbackBaseDir, string role, string suiteName) =>
        elviHome != null
            ? EnsureParentDir(Path.Combine(elviHome, "Storage", "Character", role, $"{suiteName}.json"))
            : Path.Combine(fallbackBaseDir, "config.json");

    public static bool IsTempDirectory(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        Path.GetFullPath(dir).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase);

    public static string ResolveTempDir(string? elviHome, string fallbackDir, string tempSubDir) =>
        elviHome != null && !IsTempDirectory(fallbackDir)
            ? Path.Combine(elviHome, "Temp", tempSubDir)
            : fallbackDir;

    public static string? ResolveRuntimePath(string? elviHome, params string[] parts)
    {
        if (elviHome == null)
            return null;
        string[] all = new string[parts.Length + 2];
        all[0] = elviHome;
        all[1] = "Runtime";
        Array.Copy(parts, 0, all, 2, parts.Length);
        return Path.Combine(all);
    }

    private static string EnsureParentDir(string filePath)
    {
        string? parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        return filePath;
    }
}

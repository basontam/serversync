namespace ServerSync.Core.Platform;

/// <summary>
/// 外部可执行文件定位。探测顺序：随应用分发的产物 → PATH → 常见安装位置 → 用户自配。
/// </summary>
public static class ToolLocator
{
    public static string? FindMutagen(string? configuredPath = null)
    {
        if (IsUsable(configuredPath))
        {
            return configuredPath;
        }

        var candidates = new List<string>
        {
            // 随应用分发（规格 §3.1 的分发策略）
            Path.Combine(AppContext.BaseDirectory, "runtime", "mutagen", "mutagen.exe"),
            Path.Combine(AppContext.BaseDirectory, "mutagen.exe"),
        };

        candidates.AddRange(FromPath("mutagen.exe"));

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "ServerSync", "bin", "mutagen.exe"));
        candidates.Add(Path.Combine(local, "Programs", "mutagen", "mutagen.exe"));

        return candidates.FirstOrDefault(IsUsable);
    }

    public static string? FindTtmux(string? configuredPath = null) =>
        FindTtmux(configuredPath, AppContext.BaseDirectory, FindInstalledTtmux);

    internal static string? FindTtmux(string? configuredPath, string appDirectory, Func<string?> findInstalled)
    {
        return ResolveConfiguredTtmuxPath(configuredPath)
            ?? new[]
            {
                Path.Combine(appDirectory, "ttmux.exe"),
                Path.Combine(appDirectory, "ttmux-win32-x64", "ttmux.exe"),
            }.FirstOrDefault(IsUsable)
            ?? findInstalled();
    }

    private static string? FindInstalledTtmux()
    {
        // 用户偏好把版本化解压目录放 D:\ttmux-vXXX\ttmux-win32-x64\
        // → 取版本号最大的那个（v076 > v075）
        var versioned = FindNewestVersionedTtmux();
        if (versioned is not null)
        {
            return versioned;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>
        {
            Path.Combine(local, "Programs", "ttmux", "ttmux.exe"),
        };

        candidates.AddRange(FromPath("ttmux.exe"));

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.Add(Path.Combine(pf, "ttmux", "ttmux.exe"));

        return candidates.FirstOrDefault(IsUsable);
    }

    /// <summary>
    /// 扫描各盘根下的 D:\ttmux-vXXX\ttmux-win32-x64\ 形态目录，取版本号最大者。
    /// 兼容 v075 / v0.7.5 / v076 等命名，按数字序列比较。
    /// </summary>
    internal static string? FindNewestVersionedTtmux()
    {
        var result = (path: string.Empty, version: new Version(0, 0));

        foreach (var drive in DriveInfo.GetDrives()
                     .Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(drive.RootDirectory.FullName, "ttmux-v*");
            }
            catch
            {
                continue;
            }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                var digits = new string(
                    name.Where(char.IsDigit).ToArray());   // "ttmux-v0.7.6" → "076"

                if (digits.Length < 2)
                {
                    continue;
                }

                // 三位数 → major.minor；两位数 → 0.X
                var major = digits.Length >= 3 ? digits[0] - '0' : 0;
                var minorText = digits.Length >= 3 ? digits[1..] : digits;
                if (!int.TryParse(
                        minorText,
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var minor))
                {
                    // 根目录下可能存在名字很长的 ttmux-v* 目录；不能让
                    // 版本探测因 int 溢出中断应用启动或测试。
                    continue;
                }

                var v = new Version(major, minor);

                if (v > result.version)
                {
                    var exe = Path.Combine(dir, "ttmux-win32-x64", "ttmux.exe");
                    if (File.Exists(exe))
                    {
                        result = (exe, v);
                    }
                }
            }
        }

        return result.version.Major > 0 || result.version.Minor > 0
            ? result.path
            : null;
    }

    public static string? FindSsh()
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<string>
        {
            Path.Combine(win, "System32", "OpenSSH", "ssh.exe"),
        };

        candidates.AddRange(FromPath("ssh.exe"));
        candidates.Add(@"C:\Program Files\Git\usr\bin\ssh.exe");

        return candidates.FirstOrDefault(IsUsable);
    }

    /// <summary>
    /// 解析用户配置的 ttmux 路径。既接受 ttmux.exe，也接受包含 ttmux.exe 的目录。
    /// 空值或无效路径返回 null，由调用方决定是否回退到自动探测。
    /// </summary>
    public static string? ResolveConfiguredTtmuxPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return null;
        }

        try
        {
            var candidate = Path.GetFullPath(configuredPath.Trim().Trim('"'));
            if (Directory.Exists(candidate))
            {
                candidate = Path.Combine(candidate, "ttmux.exe");
            }

            return IsUsable(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Git：Git 历史交接需要本地 Git，而不是文件级复制 .git。</summary>
    public static string? FindGit()
    {
        var candidates = new List<string>();
        candidates.AddRange(FromPath("git.exe"));
        candidates.Add(@"C:\Program Files\Git\cmd\git.exe");
        candidates.Add(@"C:\Program Files\Git\bin\git.exe");

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Programs", "Git", "cmd", "git.exe"));

        return candidates.FirstOrDefault(IsUsable);
    }

    /// <summary>scp：用于传输 Git bundle，保留完整对象库和引用。</summary>
    public static string? FindScp()
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<string>
        {
            Path.Combine(win, "System32", "OpenSSH", "scp.exe"),
        };

        candidates.AddRange(FromPath("scp.exe"));
        candidates.Add(@"C:\Program Files\Git\usr\bin\scp.exe");

        return candidates.FirstOrDefault(IsUsable);
    }

    /// <summary>本地 tar：优先系统 bsdtar，回退 Git 自带。</summary>
    public static string? FindTar()
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<string>
        {
            Path.Combine(win, "System32", "tar.exe"),
        };

        candidates.AddRange(FromPath("tar.exe"));
        candidates.Add(@"C:\Program Files\Git\usr\bin\tar.exe");

        return candidates.FirstOrDefault(IsUsable);
    }

    /// <summary>rsync：当前环境通常没有。找到才允许启用，我们不分发它（GPLv3）。</summary>
    public static string? FindRsync()
    {
        var candidates = new List<string>();
        candidates.AddRange(FromPath("rsync.exe"));

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "ServerSync", "bin", "rsync.exe"));
        candidates.Add(@"C:\msys64\usr\bin\rsync.exe");
        candidates.Add(@"C:\cygwin64\bin\rsync.exe");

        return candidates.FirstOrDefault(IsUsable);
    }

    private static IEnumerable<string> FromPath(string exeName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
        {
            yield break;
        }

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string combined;
            try
            {
                combined = Path.Combine(dir.Trim('"'), exeName);
            }
            catch (ArgumentException)
            {
                continue;
            }

            yield return combined;
        }
    }

    private static bool IsUsable(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}

/// <summary>SSH 环境体检。首跑引导用。</summary>
public sealed record SshEnvironment(
    string? SshPath,
    bool ConfigExists,
    string ConfigPath,
    IReadOnlyList<string> Hosts,
    bool AgentRunning,
    bool HasUnencryptedKey)
{
    /// <summary>
    /// ssh-agent 只在私钥带 passphrase 时才必需。
    /// 若存在未加密私钥，ssh 会直接读取密钥文件，免密登录照常可用。
    /// </summary>
    public bool NeedsAgent => !HasUnencryptedKey;

    public bool IsReady => SshPath is not null && (AgentRunning || HasUnencryptedKey);

    public string AgentAdvice => (AgentRunning, HasUnencryptedKey) switch
    {
        (true, _) => "运行中",
        (false, true) => "未运行（未加密私钥可直接使用）",
        (false, false) => "未运行（如使用加密私钥，请启动并加载；最终以连接检查为准）",
    };
}

public static class SshConfigReader
{
    /// <summary>读取 ~/.ssh/config 的 Host 别名。只读主机名，不碰任何密钥内容。</summary>
    public static SshEnvironment Inspect()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sshDir = Path.Combine(home, ".ssh");
        var configPath = Path.Combine(sshDir, "config");
        var hosts = new List<string>();

        if (File.Exists(configPath))
        {
            foreach (var raw in File.ReadLines(configPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                if (!line.StartsWith("Host", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 排除 HostName / HostKeyAlias 等
                var rest = line[4..];
                if (rest.Length == 0 || !char.IsWhiteSpace(rest[0]))
                {
                    continue;
                }

                foreach (var alias in rest.Split(
                             [' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    // 通配条目不作为可选工作区
                    if (alias is "*" || alias.Contains('*', StringComparison.Ordinal))
                    {
                        continue;
                    }

                    hosts.Add(alias);
                }
            }
        }

        return new SshEnvironment(
            ToolLocator.FindSsh(),
            File.Exists(configPath),
            configPath,
            hosts,
            IsAgentRunning(),
            HasUnencryptedPrivateKey(sshDir));
    }

    private static bool IsAgentRunning()
    {
        try
        {
            return System.Diagnostics.Process.GetProcessesByName("ssh-agent").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断是否存在未加密私钥。只读文件头部的格式标记，不解析、不外传密钥内容。
    /// </summary>
    private static bool HasUnencryptedPrivateKey(string sshDir)
    {
        if (!Directory.Exists(sshDir))
        {
            return false;
        }

        string[] names = ["id_rsa", "id_ed25519", "id_ecdsa", "id_dsa"];

        foreach (var name in names)
        {
            var path = Path.Combine(sshDir, name);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                // 加密私钥在头部含 "ENCRYPTED"（PEM）或 "Proc-Type"（旧格式）；
                // OpenSSH 新格式的加密密钥则在 base64 体内含 KDF 名，头三行不足以判断，
                // 故此处仅做保守判断：明确无加密标记时才认为未加密。
                var head = File.ReadLines(path).Take(3).ToArray();
                var joined = string.Join('\n', head);

                if (joined.Contains("ENCRYPTED", StringComparison.OrdinalIgnoreCase) ||
                    joined.Contains("Proc-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return true;
            }
            catch
            {
                // 无读取权限则跳过
            }
        }

        return false;
    }
}

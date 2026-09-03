using System.Security.Cryptography;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 计算跨平台内容身份。
/// 文本文件将 CRLF 规范化为 LF 后再计算哈希；二进制文件保持原始字节语义。
/// 这只影响比较，不会改写端点上的文件。
/// </summary>
public static class ContentHasher
{
    private const int BufferSize = 1024 * 1024;

    private static readonly HashSet<string> TextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".editorconfig",
        ".env",
        ".gitattributes",
        ".gitignore",
        ".gitmodules",
        "AGENTS.md",
        "CLAUDE.md",
        "CODEOWNERS",
        "Dockerfile",
        "GNUmakefile",
        "LICENSE",
        "Makefile",
        "Procfile",
        "README",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bash",
        ".bat",
        ".c",
        ".cfg",
        ".cmd",
        ".conf",
        ".config",
        ".cpp",
        ".cs",
        ".css",
        ".diff",
        ".env",
        ".fish",
        ".fs",
        ".fsx",
        ".gql",
        ".graphql",
        ".h",
        ".hpp",
        ".htm",
        ".html",
        ".ini",
        ".java",
        ".js",
        ".json",
        ".jsonl",
        ".jsx",
        ".kt",
        ".kts",
        ".less",
        ".lock",
        ".mjs",
        ".md",
        ".markdown",
        ".patch",
        ".pl",
        ".pm",
        ".properties",
        ".ps1",
        ".py",
        ".rb",
        ".rs",
        ".scss",
        ".sh",
        ".sql",
        ".svelte",
        ".toml",
        ".ts",
        ".tsx",
        ".txt",
        ".vbs",
        ".vb",
        ".vue",
        ".xml",
        ".yaml",
        ".yml",
        ".zsh",
    };

    /// <summary>判断路径是否应按跨平台文本语义计算内容身份。</summary>
    public static bool ShouldNormalizeLineEndings(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var normalized = path.Replace('\\', '/');
        var fileNameStart = normalized.LastIndexOf('/') + 1;
        var fileName = normalized[fileNameStart..];

        if (TextFileNames.Contains(fileName) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Git 的 refs、日志和少量根级元数据是文本；index/objects 等仍按二进制处理。
        if (normalized.Equals(".git/HEAD", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/ORIG_HEAD", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/FETCH_HEAD", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/description", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/config", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/packed-refs", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".git/COMMIT_EDITMSG", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".git/logs/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".git/refs/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".git/info/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var extensionStart = fileName.LastIndexOf('.');
        return extensionStart > 0 && TextExtensions.Contains(fileName[extensionStart..]);
    }

    /// <summary>
    /// 对流计算 SHA-256。文本把每行末尾的 CRLF 规范化为 LF，保留其他字节。
    /// </summary>
    public static byte[] Compute(Stream stream, string path)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(path);

        if (!ShouldNormalizeLineEndings(path))
        {
            return SHA256.HashData(stream);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var input = new byte[BufferSize];
        var output = new byte[BufferSize + 1];
        var pendingCr = false;

        int read;
        while ((read = stream.Read(input, 0, input.Length)) > 0)
        {
            var outputCount = 0;
            for (var i = 0; i < read; i++)
            {
                var current = input[i];

                if (pendingCr)
                {
                    if (current == (byte)'\n')
                    {
                        output[outputCount++] = (byte)'\n';
                        pendingCr = false;
                        continue;
                    }

                    output[outputCount++] = (byte)'\r';
                    pendingCr = false;
                }

                if (current == (byte)'\r')
                {
                    pendingCr = true;
                }
                else
                {
                    output[outputCount++] = current;
                }
            }

            if (outputCount > 0)
            {
                hash.AppendData(output.AsSpan(0, outputCount));
            }
        }

        return hash.GetHashAndReset();
    }
}

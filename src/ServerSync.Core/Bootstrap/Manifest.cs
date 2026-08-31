using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerSync.Core.Bootstrap;

/// <summary>
/// 首包清单条目。放在压缩包内根目录 `.serversync-manifest.jsonl`。
/// 用 JSONL（一行一条）而非单个 JSON：10 万文件时不占内存，可流式读写，
/// 且中途解析失败仍能拿到已解析部分。
/// </summary>
public sealed class ManifestEntry
{
    [JsonPropertyName("p")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("s")]
    public long Size { get; set; }

    /// <summary>mtime，UTC epoch 毫秒。避免任何时区/精度歧义。</summary>
    [JsonPropertyName("m")]
    public long MtimeMs { get; set; }

    /// <summary>Unix 权限位十进制（420=0644，493=0755）。</summary>
    [JsonPropertyName("mode")]
    public int? Mode { get; set; }

    [JsonPropertyName("d")]
    public bool IsDir { get; set; }

    [JsonPropertyName("sym")]
    public bool IsSymlink { get; set; }

    /// <summary>符号链接目标（IsSymlink=true 时必填）。</summary>
    [JsonPropertyName("t")]
    public string? LinkTarget { get; set; }
}

/// <summary>清单首行 header，用于解压端决定是否需要还原 pass。</summary>
public sealed class ManifestHeader
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("gen")]
    public string Generator { get; set; } = "ServerSync/1.0";

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");

    [JsonPropertyName("srcRoot")]
    public string SourceRoot { get; set; } = string.Empty;

    /// <summary>tar.gz / zip / 7z / tar.zst</summary>
    [JsonPropertyName("format")]
    public string Format { get; set; } = string.Empty;

    /// <summary>实际打包工具，如 tar / 7z / zip。</summary>
    [JsonPropertyName("tool")]
    public string Tool { get; set; } = string.Empty;

    [JsonPropertyName("entryCount")]
    public int EntryCount { get; set; }

    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    /// <summary>
    /// 打包方是否保证时间戳无损。
    /// tar 原生保真；zip 取决于是否写入 UT 扩展字段（0x5455）。
    /// 为 false 时解压端【必须】跑还原 pass。
    /// </summary>
    [JsonPropertyName("timestampsReliable")]
    public bool TimestampsReliable { get; set; }
}

public sealed class Manifest
{
    public const string FileName = ".serversync-manifest.jsonl";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public ManifestHeader Header { get; init; } = new();

    public List<ManifestEntry> Entries { get; init; } = [];

    public int EntryCount => Entries.Count;

    /// <summary>从 Entry 集合构建清单。</summary>
    public static Manifest From(
        IEnumerable<Models.Entry> entries,
        string sourceRoot,
        string format,
        string tool,
        bool timestampsReliable)
    {
        var list = entries
            .Select(e => new ManifestEntry
            {
                Path = e.Path,
                Size = e.IsDir ? 0 : e.Size,
                MtimeMs = e.MtimeMs,
                Mode = e.UnixMode,
                IsDir = e.IsDir,
                IsSymlink = e.IsSymlink,
                LinkTarget = e.LinkTarget,
            })
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToList();

        return new Manifest
        {
            Header = new ManifestHeader
            {
                SourceRoot = sourceRoot,
                Format = format,
                Tool = tool,
                EntryCount = list.Count,
                TotalBytes = list.Where(e => !e.IsDir).Sum(e => e.Size),
                TimestampsReliable = timestampsReliable,
            },
            Entries = list,
        };
    }

    /// <summary>流式写出 JSONL。首行 header，后续每行一条 entry。</summary>
    public async Task WriteToAsync(string filePath, CancellationToken ct = default)
    {
        var dir = System.IO.Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var stream = new FileStream(
            filePath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

        await writer.WriteLineAsync(
            JsonSerializer.Serialize(Header, JsonOptions).AsMemory(), ct).ConfigureAwait(false);

        foreach (var e in Entries)
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(e, JsonOptions).AsMemory(), ct).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>流式读取 JSONL。坏行跳过而非整体失败。</summary>
    public static async Task<Manifest> ReadFromAsync(
        string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"清单文件不存在：{filePath}", filePath);
        }

        ManifestHeader? header = null;
        var entries = new List<ManifestEntry>();

        using var reader = new StreamReader(filePath, Encoding.UTF8);
        var isFirst = true;

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                if (isFirst)
                {
                    header = JsonSerializer.Deserialize<ManifestHeader>(line, JsonOptions);
                    isFirst = false;
                    continue;
                }

                var entry = JsonSerializer.Deserialize<ManifestEntry>(line, JsonOptions);
                if (entry is not null && entry.Path.Length > 0)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // 坏行跳过：宁可少还原几个文件，也不要整包失败
                isFirst = false;
            }
        }

        return new Manifest
        {
            Header = header ?? new ManifestHeader(),
            Entries = entries,
        };
    }

    public static string PathIn(string root) =>
        System.IO.Path.Combine(root, FileName);
}

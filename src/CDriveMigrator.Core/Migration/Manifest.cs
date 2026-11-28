namespace CDriveMigrator.Core.Migration;

public sealed record ManifestEntry(string RelativePath, long Length, DateTime LastWriteUtc);

/// <summary>"备份清单"：迁移前源目录的文件列表，用于复制后校验与冒烟测试。</summary>
public sealed record FileManifest
{
    public required string RootPath { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<ManifestEntry> Files { get; init; } = Array.Empty<ManifestEntry>();
    public IReadOnlyList<string> Directories { get; init; } = Array.Empty<string>();
    public int SkippedReparsePoints { get; init; }
    public int DriverFiles { get; init; }
    public int Inaccessible { get; init; }

    public long TotalBytes => Files.Sum(f => f.Length);

    /// <summary>以源目录"当前状态"更新部分条目：stamp 为 null 表示源中已不存在，从清单移除。</summary>
    public FileManifest WithUpdated(IReadOnlyDictionary<string, FileStamp?> current)
    {
        var map = Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, stamp) in current)
        {
            if (stamp is null) map.Remove(rel);
            else map[rel] = new ManifestEntry(rel, stamp.Length, stamp.LastWriteUtc);
        }
        return this with { Files = map.Values.ToList() };
    }
}

/// <summary>文件当前的大小与修改时间（用于判断源文件是否仍在被写入）。</summary>
public sealed record FileStamp(long Length, DateTime LastWriteUtc);

public sealed record VerifyResult(bool Ok, int MissingFiles, int SizeMismatches, int ExtraFiles, IReadOnlyList<string> Samples)
{
    /// <summary>所有缺失或大小不一致的文件（相对路径），用于定点补拷。</summary>
    public IReadOnlyList<string> MismatchedPaths { get; init; } = Array.Empty<string>();

    public string Summary => Ok
        ? "校验通过"
        : $"校验失败：缺失 {MissingFiles}、大小不一致 {SizeMismatches}；示例：{string.Join(", ", Samples.Take(5))}";

    public static VerifyResult Compare(FileManifest expected, IReadOnlyDictionary<string, long> actualFiles)
    {
        int missing = 0, mismatch = 0;
        var samples = new List<string>();
        var bad = new List<string>();
        foreach (var f in expected.Files)
        {
            if (!actualFiles.TryGetValue(f.RelativePath, out var len))
            {
                missing++;
                bad.Add(f.RelativePath);
                if (samples.Count < 20) samples.Add("缺失:" + f.RelativePath);
            }
            else if (len != f.Length)
            {
                mismatch++;
                bad.Add(f.RelativePath);
                if (samples.Count < 20) samples.Add("大小:" + f.RelativePath);
            }
        }
        var expectedSet = new HashSet<string>(expected.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        int extra = actualFiles.Keys.Count(k => !expectedSet.Contains(k));
        return new VerifyResult(missing == 0 && mismatch == 0, missing, mismatch, extra, samples) { MismatchedPaths = bad };
    }
}
